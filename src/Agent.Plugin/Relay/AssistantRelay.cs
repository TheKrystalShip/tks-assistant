using System.Text.Json;
using System.Threading.Channels;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The routes a plugin's people call (<c>docs/wire-contract.md</c>). Each resolves the caller with the
/// plugin's own <see cref="IPluginPeople"/>, then acts on the harness for that person's subject: the
/// harness files conversations and memory under the subject, so a path can only reach the caller's own.
/// </summary>
internal sealed class AssistantRelay(
    HarnessClient harness,
    PluginRegistration registration,
    PluginTurns turns,
    IPluginPeople people,
    IPluginTurnContext turnContext,
    ConfirmationBook confirmationBook,
    ConfirmationService confirmations,
    PluginPresence presence,
    PluginEventHub hub,
    PluginSpeech speech,
    IEnumerable<IPluginReviewAccess> reviewAccess,
    IEnumerable<IPluginTool> tools,
    TimeProvider clock,
    ILogger<AssistantRelay> logger)
{
    private const string DefaultConversation = "default";

    /// <summary>The largest file an upload reads, as the harness bounds it.</summary>
    private const int MaxUploadBytes = AttachmentUploads.MaxBytes;

    /// <summary>How long a stream may be silent before it carries a comment line, so no idle reaper drops the socket.</summary>
    private static readonly TimeSpan Keepalive = TimeSpan.FromSeconds(15);
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    public RouteGroupBuilder Map(IEndpointRouteBuilder routes, string prefix)
    {
        var group = routes.MapGroup(prefix);

        Route(group, "POST", "/turn", TurnAsync);
        Route(group, "GET", "/turns", RunningTurnsAsync);
        Route(group, "DELETE", "/turns/{turnId}", CancelAsync);
        Route(group, "GET", "/turns/{turnId}/events", EventsAsync);

        Route(group, "POST", "/confirm", ConfirmAsync);
        Route(group, "GET", "/events", PersonEventsAsync);

        MapNotificationRoutes(group);

        Route(group, "POST", "/conversations/{id}/turns/{recordId}/feedback", FeedbackAsync);
        Route(group, "POST", "/conversations/{id}/compact", CompactAsync);
        Route(group, "POST", "/attachments", UploadAsync);

        Route(group, "POST", "/commands/{name}", CommandAsync);
        Route(group, "GET", "/tools", ToolsAsync);
        Route(group, "GET", "/skills", SkillsAsync);

        Route(group, "GET", "/review/people", http => ReviewAsync(http, HarnessRoutes.ReviewPeople));
        Route(group, "GET", "/review/conversations", http => ReviewAsync(http, HarnessRoutes.ReviewConversations));
        Route(group, "GET", "/review/people/{subject}/conversations/{id}",
            http => ReviewAsync(http, HarnessRoutes.ReviewConversation(Value(http, "subject"), Value(http, "id"))));
        Route(group, "GET", "/review/people/{subject}/conversations/{id}/attachments/{attachmentId}",
            http => ReviewAsync(
                http, HarnessRoutes.ReviewAttachment(Value(http, "subject"), Value(http, "id"), Value(http, "attachmentId")), file: true));
        Route(group, "GET", "/review/usage", http => ReviewAsync(http, HarnessRoutes.ReviewUsage));

        Route(group, "GET", "/speech", SpeechCapabilitiesAsync);
        Route(group, "POST", "/speech/wake", SpeechWakeAsync);
        Route(group, "POST", "/speech/transcribe", SpeechTranscribeAsync);
        Route(group, "POST", "/speech/scan", SpeechScanAsync);
        Route(group, "POST", "/speech/say", SpeechSayAsync);

        // Every other route the harness marks for a person is relayed as it is published, so a route the
        // harness gains reaches the site without a change here. An explicit route above wins where the
        // relay does work of its own.
        group.MapMethods("/{**path}", PassedMethods, PersonRouteAsync);
        return group;
    }

    private static readonly string[] PassedMethods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    /// <summary>The largest body a relayed route takes; the harness's own routes of this kind take small JSON.</summary>
    private const int MaxPassedBodyBytes = 1024 * 1024;

    private static void Route(RouteGroupBuilder group, string method, string pattern, RequestDelegate handler) =>
        group.MapMethods(pattern, [method], handler);

    // A route the harness marked for a person, relayed for the person signed in: the path the harness is
    // called with names their verified subject and the caller's own values for everything else. A request
    // matching no marked route is 404 before anything is asked of the caller.
    private async Task PersonRouteAsync(HttpContext http)
    {
        PersonRouteTable table;
        try
        {
            table = await registration.PersonRoutesAsync(http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var below = "/" + (http.Request.RouteValues["path"]?.ToString() ?? "");
        if (table.Find(http.Request.Method, below) is not { } match)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is no such route.", HarnessErrors.NotFound);
            return;
        }

        if (await SignedInAsync(http) is not { } person)
            return;

        if (match.PathFor(person.Subject) is not { } path)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
            return;
        }

        byte[]? body = null;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsDelete(http.Request.Method))
        {
            body = await ReadBoundedAsync(http, MaxPassedBodyBytes);
            if (body is null)
            {
                await Refusals.WriteAsync(
                    http.Response, StatusCodes.Status413PayloadTooLarge, "That request is too large.", HarnessErrors.BadRequest);
                return;
            }

            if (body.Length == 0 && HttpMethods.IsPost(http.Request.Method))
                body = "{}"u8.ToArray();
        }

        await ForwardAsync(
            http, () => harness.ForwardAsync(
                new HttpMethod(http.Request.Method), path + http.Request.QueryString.Value, body, http.RequestAborted),
            match.Download);
    }

    private static string Value(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString() ?? "";

    // ---- turns --------------------------------------------------------------------------------

    private async Task TurnAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, BrowserWireJsonContext.Default.TurnBody);
        if (body is null
            || (string.IsNullOrWhiteSpace(body.Prompt) && body.Answers is not { Count: > 0 } && body.Attachments is not { Count: > 0 }))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "prompt is required unless answers or attachments are given.", HarnessErrors.BadRequest);
            return;
        }

        var conversationId = string.IsNullOrWhiteSpace(body.ConversationId) ? DefaultConversation : body.ConversationId;
        var ct = http.RequestAborted;
        ActiveTurn turn;
        try
        {
            var context = await turnContext.BuildAsync(person, conversationId, ct);
            turn = await turns.StartAsync(
                new StartTurn(
                    person,
                    conversationId,
                    string.IsNullOrWhiteSpace(body.MessageId) ? Guid.NewGuid().ToString("N") : body.MessageId,
                    body.Prompt ?? "",
                    string.Equals(body.Style, "voice", StringComparison.OrdinalIgnoreCase),
                    context,
                    // Audio travels as frames, so only a caller reading the stream can be read to.
                    body.Speak == true && WantsStream(http),
                    SpeechFormats.IsKnown(body.SpeechFormat) ? body.SpeechFormat! : SpeechFormats.Wav,
                    body.Answers,
                    body.Attachments),
                ct);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (WantsStream(http))
        {
            await StreamAsync(http, turn, after: 0);
            return;
        }

        // A caller that cannot stream is the only one watching: if it goes away the turn has no reader.
        using var present = presence.Enter(person.Subject);
        try
        {
            await turn.Completion.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await turns.CancelAsync(turn);
            return;
        }

        if (turn.Final is { } final)
        {
            await WriteJsonAsync(http.Response, StatusCodes.Status200OK, new TurnAnswerWire
            {
                Text = final.Text,
                CompletedAt = clock.GetUtcNow(),
                Usage = final.Usage,
                TurnId = final.RecordId,
            }, BrowserWireJsonContext.Default.TurnAnswerWire);
            return;
        }

        var failure = turn.Failure;
        if (failure is { Code: "cancelled" } || failure is null)
            await Refusals.WriteAsync(http.Response, StatusCodes.Status409Conflict, "The turn was cancelled.", "cancelled");
        else
            await Refusals.WriteAsync(http.Response, StatusCodes.Status502BadGateway, failure.Message, failure.Code);
    }

    private async Task EventsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var after = http.Request.Query.TryGetValue("after", out var query) && long.TryParse(query, out var fromQuery)
            ? fromQuery
            : long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var fromHeader) ? fromHeader : 0;

        // A turn this process opened for the person is followed directly. One it does not know (opened
        // before it restarted, or by a surface of the person's in another process) is asked of the
        // harness, which follows it only for the person who opened it.
        if (turns.Find(Value(http, "turnId"), person.Subject) is { } turn)
        {
            await StreamAsync(http, turn, Math.Max(0, after));
            return;
        }

        using var present = presence.Enter(person.Subject);
        HarnessFrameStream stream;
        try
        {
            stream = await harness.ReattachPersonTurnAsync(person.Subject, Value(http, "turnId"), Math.Max(0, after), http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using (stream)
            await BrowserStream.WriteAsync(http, stream, "", clock);
    }

    // The person's turns that have not ended, which a surface opened after the turns began lists to find
    // the ones to follow.
    private async Task RunningTurnsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        await ForwardAsync(http, () => harness.ForwardAsync(
            HttpMethod.Get, HarnessRoutes.PersonTurns(person.Subject), null, http.RequestAborted));
    }

    private async Task StreamAsync(HttpContext http, ActiveTurn turn, long after)
    {
        // The stream shows the person every frame, a proposal included, for as long as it is open.
        using var present = presence.Enter(turn.Person.Subject);
        HarnessFrameStream stream;
        try
        {
            stream = await harness.ReattachAsync(turn.TurnId, after, http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using (stream)
            await BrowserStream.WriteAsync(http, stream, turn.ConversationId, clock);
    }

    private async Task CancelAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        if (turns.Find(Value(http, "turnId"), person.Subject) is { } turn)
        {
            await turns.CancelAsync(turn);
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        try
        {
            await harness.CancelPersonTurnAsync(person.Subject, Value(http, "turnId"), http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // ---- confirmation -------------------------------------------------------------------------

    private async Task ConfirmAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, BrowserWireJsonContext.Default.ConfirmBody);
        var decision = body?.Decision?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(body?.Handle) || decision is not ("confirm" or "decline" or "keep" or "undo"))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "A handle and a decision are required: confirm or decline for a proposal, keep or undo for a change.", HarnessErrors.BadRequest);
            return;
        }

        // A change or edit waits however long the person takes, so the plugin may have restarted since it was
        // made: the harness keeps it with the conversation, and it is held again from there.
        var peeked = confirmationBook.Peek(body.Handle)
            ?? (string.IsNullOrWhiteSpace(body.ConversationId) ? null : await RestoreAsync(person, body.ConversationId, body.Handle, http.RequestAborted));

        // A proposal is confirmed or declined, and a change or an edit kept or undone. A decision of the other
        // kind is refused before anything is taken, so the entry is still there for the right one.
        if (peeked is not null && peeked.IsChange != (decision is "keep" or "undo"))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                peeked.IsChange ? "That is a change: keep it or undo it." : "That is a proposal: confirm it or decline it.",
                HarnessErrors.BadRequest);
            return;
        }

        // Only the person it was staged for can redeem it, and a handle presented by anybody else is left
        // standing: consuming it would let a wrong guess destroy an action somebody is about to approve.
        var claim = confirmationBook.Claim(body.Handle, person.Subject, out var action);
        switch (claim)
        {
            case ClaimOutcome.Unknown:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is nothing waiting under that handle.", "confirmation-unknown");
                return;
            case ClaimOutcome.NotYours:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "That action is waiting on somebody else.", "forbidden");
                return;
            case ClaimOutcome.Handled:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status409Conflict, "That action has already been decided.", "confirmation-handled");
                return;
            case ClaimOutcome.Expired:
                await confirmations.ExpireAsync(action!);
                await Refusals.WriteAsync(http.Response, StatusCodes.Status410Gone, "That action expired before anybody decided.", "confirmation-expired");
                return;
        }

        // Declining a proposal, keeping a change and undoing an edit run nothing; the rest run the held code.
        if (!action!.Runs(decision))
        {
            await confirmations.DeclineAsync(action);
            var declined = new ConfirmResultWire
            {
                Handle = action.Handle,
                Decision = decision,
                Status = action.SettledWithoutRunning,
                Success = true,
                Text = action.Kind switch
                {
                    ConfirmationKinds.Change => "Kept.",
                    ConfirmationKinds.Edit => "Discarded; nothing was written.",
                    _ => "Cancelled.",
                },
            };
            if (WantsStream(http))
            {
                await BrowserStream.StartAsync(http);
                await BrowserStream.WriteFrameAsync(http.Response, declined, http.RequestAborted);
            }
            else
                await WriteJsonAsync(http.Response, StatusCodes.Status200OK, declined, BrowserWireJsonContext.Default.ConfirmResultWire);
            return;
        }

        // Every confirmation streams when asked to, because an action can be slow and silent and buffered
        // into one response that silence is what an idle-connection reaper drops. Everything that can
        // refuse is decided above, so a stale handle is a plain 4xx and never a 200 with a failure inside.
        if (WantsStream(http))
            await StreamConfirmAsync(http, action!, person);
        else
            await WriteConfirmedAsync(http, action!, await confirmations.ConfirmAsync(action!, person, fromNotification: false, progress: null));
    }

    // A change or edit of the person's conversation that the harness keeps and this plugin no longer holds,
    // held again with the code its tool writes or reverses it with; null when there is none or no tool for it.
    private async Task<HeldAction?> RestoreAsync(PluginPerson person, string conversationId, string handle, CancellationToken cancellationToken)
    {
        HeldChanges held;
        try
        {
            held = await harness.HeldChangesAsync(person.Subject, conversationId, cancellationToken);
        }
        catch (HarnessException ex)
        {
            logger.LogWarning("The harness could not say what waits in a conversation: {Error}", ex.Error);
            return null;
        }

        if (held.Changes.FirstOrDefault(c => c.Confirmation.Handle == handle) is not { } change
            || tools.OfType<IChangeTool>().FirstOrDefault(t => t.Name == change.Tool) is not { } tool)
            return null;

        var payload = change.Confirmation.Payload ?? default;
        Func<StagedRun, Task<StagedResult>> execute = change.Confirmation.Kind == ConfirmationKinds.Edit
            ? run => tool.WriteAsync(payload, run)
            : run => tool.ReverseAsync(payload, run);
        return confirmationBook.Restore(person, conversationId, tool.Name, change.Confirmation, execute);
    }

    private async Task StreamConfirmAsync(HttpContext http, HeldAction action, PluginPerson person)
    {
        var ct = http.RequestAborted;
        var steps = Channel.CreateUnbounded<string>();
        var work = confirmations.ConfirmAsync(action, person, fromNotification: false, text => steps.Writer.WriteAsync(text).AsTask());
        _ = work.ContinueWith(_ => steps.Writer.TryComplete(), TaskScheduler.Default);

        try
        {
            await BrowserStream.StartAsync(http);
            while (true)
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quiet.CancelAfter(Keepalive);
                try
                {
                    if (!await steps.Reader.WaitToReadAsync(quiet.Token))
                        break;
                    while (steps.Reader.TryRead(out var step))
                        await BrowserStream.WriteFrameAsync(http.Response, new ConfirmProgressWire { Label = step }, ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await BrowserStream.WriteTextAsync(http.Response, ": keepalive\n\n", ct);
                }
            }

            await BrowserStream.WriteFrameAsync(http.Response, ResultOf(action, await work), ct);
        }
        catch (OperationCanceledException)
        {
            // The caller went away. The action goes on running and its end is recorded all the same.
        }
        catch (IOException)
        {
        }
    }

    private Task WriteConfirmedAsync(HttpContext http, HeldAction action, ConfirmedOutcome outcome) =>
        WriteJsonAsync(http.Response, StatusCodes.Status200OK, ResultOf(action, outcome), BrowserWireJsonContext.Default.ConfirmResultWire);

    private static ConfirmResultWire ResultOf(HeldAction action, ConfirmedOutcome outcome) => new()
    {
        Handle = action.Handle,
        Decision = action.Kind switch
        {
            ConfirmationKinds.Change => "undo",
            ConfirmationKinds.Edit => "keep",
            _ => "confirm",
        },
        Status = outcome.Status,
        Success = outcome.Result.Success,
        Text = outcome.Result.Text,
        Card = outcome.Result.Card,
    };

    // ---- person events ------------------------------------------------------------------------

    private async Task PersonEventsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var after = http.Request.Query.TryGetValue("after", out var query) && long.TryParse(query, out var fromQuery)
            ? fromQuery
            : long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var fromHeader) ? fromHeader : 0;
        var ct = http.RequestAborted;

        using var present = presence.Enter(person.Subject);
        HarnessFrameStream stream;
        try
        {
            stream = await harness.PersonEventsAsync(person.Subject, Math.Max(0, after), ct);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using (stream)
        {
            using var follower = hub.Follow(person.Subject);

            // A null item is a comment line. The harness's events and the plugin's own meet here, so one
            // writer owns the response.
            var merged = Channel.CreateUnbounded<BrowserFrame?>();
            var relay = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in stream.ReadAsync(ct))
                    {
                        if (frame is HeartbeatFrame)
                            merged.Writer.TryWrite(null);
                        else if (BrowserStream.MapEvent(frame) is { } mapped)
                            merged.Writer.TryWrite(mapped);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                }
                finally
                {
                    // The harness stream ending ends this one; the client reconnects from the last id it saw.
                    merged.Writer.TryComplete();
                }
            }, CancellationToken.None);
            var own = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in follower.Frames.ReadAllAsync(ct))
                        merged.Writer.TryWrite(frame);
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            try
            {
                await BrowserStream.StartAsync(http);
                await foreach (var frame in merged.Reader.ReadAllAsync(ct))
                {
                    if (frame is null)
                        await BrowserStream.WriteTextAsync(http.Response, ": keepalive\n\n", ct);
                    else
                        await BrowserStream.WriteFrameAsync(http.Response, frame, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            finally
            {
                merged.Writer.TryComplete();
                await Task.WhenAll(relay, own);
            }
        }
    }

    // ---- notifications ------------------------------------------------------------------------

    private const string PersonItem = "assistant.person";

    // The library's signed-in routes, behind the plugin's own sign-in: a convention on a subgroup resolves
    // the caller (and writes the 401, 403 or 502) before the library's handler runs. The button route is
    // mapped on the group itself, anonymous: a service worker wakes with no page and no bearer, and the
    // handle is the whole credential.
    private void MapNotificationRoutes(RouteGroupBuilder group)
    {
        var signedIn = group.MapGroup("");
        ((IEndpointConventionBuilder)signedIn).Add(builder =>
        {
            if (builder is not RouteEndpointBuilder { RequestDelegate: { } inner } route)
                return;

            route.RequestDelegate = async http =>
            {
                if (await SignedInAsync(http) is not { } person)
                    return;

                http.Items[PersonItem] = person.Subject;
                await inner(http);
            };
        });
        signedIn.MapNotifications(http => http.Items[PersonItem] as string);
        group.MapNotificationActions("/push/actions");
    }

    // ---- attachments --------------------------------------------------------------------------

    // The body is the file itself and `name` its name. The harness decides what it is; the plugin only
    // keeps a body larger than any upload from being read whole.
    private async Task UploadAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        // The host's own request limit is lower than an upload may be, and the read below is the bound.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = null;

        var file = await ReadBoundedAsync(http, MaxUploadBytes);
        if (file is null)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status413PayloadTooLarge,
                $"That file is larger than the {MaxUploadBytes / (1024 * 1024)} MB a file may be.", HarnessErrors.AttachmentRefused);
            return;
        }

        var name = http.Request.Query["name"].ToString();
        await ForwardAsync(http, () => harness.ForwardAsync(
            HttpMethod.Post, HarnessRoutes.Attachments(person.Subject, name), file, http.RequestAborted, "application/octet-stream"));
    }

    // ---- relayed routes -----------------------------------------------------------------------

    private async Task FeedbackAsync(HttpContext http)
    {
        if (!long.TryParse(Value(http, "recordId"), out var recordId))
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The turn id is not a number.", HarnessErrors.BadRequest);
            return;
        }

        await Pass(http, "POST", s => HarnessRoutes.Feedback(s, Value(http, "id"), recordId), body: true, emptyBody: "{}"u8.ToArray());
    }

    private async Task CompactAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        await ForwardAsync(http, () => registration.WithProfileAsync(
            hash => harness.ForwardAsync(
                HttpMethod.Post,
                HarnessRoutes.Compact(person.Subject, Value(http, "id")),
                JsonSerializer.SerializeToUtf8Bytes(new CompactRequest { ProfileHash = hash }, Contracts.CompactRequest),
                http.RequestAborted),
            http.RequestAborted));
    }

    private async Task CommandAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, BrowserWireJsonContext.Default.CommandBody);
        var name = Value(http, "name");
        await ForwardAsync(http, () => registration.WithProfileAsync(
            hash => harness.ForwardAsync(
                HttpMethod.Post,
                HarnessRoutes.Command(name),
                JsonSerializer.SerializeToUtf8Bytes(
                    new CommandRequest
                    {
                        Subject = person.Subject,
                        ConversationId = body?.ConversationId,
                        ProfileHash = hash,
                        Argument = body?.Argument,
                    },
                    Contracts.CommandRequest),
                http.RequestAborted),
            http.RequestAborted));
    }

    private async Task ToolsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        await WriteJsonAsync(
            http.Response, StatusCodes.Status200OK, ToolCatalogView.Of(registration.Profile), BrowserWireJsonContext.Default.ToolList);
    }

    // The skills the plugin registered, by name and description: what the assistant knows how to do, in
    // the words the person reads. A skill's body is the model's instructions and is not listed.
    private async Task SkillsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        var skills = new SkillList
        {
            Skills = [.. registration.Profile.Skills.Select(skill => new SkillView { Name = skill.Name, Description = skill.Description })],
        };
        await WriteJsonAsync(http.Response, StatusCodes.Status200OK, skills, BrowserWireJsonContext.Default.SkillList);
    }

    /// <summary>Relays one route to the harness for the signed-in person and answers what it answered.</summary>
    private async Task Pass(
        HttpContext http, string method, Func<string, string> path, bool body = false, byte[]? emptyBody = null,
        bool file = false)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        byte[]? json = null;
        if (body)
        {
            json = await ReadBytesAsync(http);
            if (json.Length == 0)
                json = emptyBody ?? json;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(new HttpMethod(method), path(person.Subject), json, http.RequestAborted), file);
    }

    /// <summary>
    /// Answers what the harness answered. A <paramref name="file"/> is an attachment's bytes: it never
    /// changes under its address, and a browser takes it as the type it is named and nothing else.
    /// </summary>
    private async Task ForwardAsync(HttpContext http, Func<Task<HarnessReply>> send, bool file = false)
    {
        HarnessReply reply;
        try
        {
            reply = await send();
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        if (!reply.IsSuccess)
        {
            await RefuseAsync(http, HarnessClient.Refusal(reply.Status, reply.Body));
            return;
        }

        http.Response.StatusCode = reply.Status;
        if (file)
        {
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        }

        if (reply.Body.Length > 0)
        {
            http.Response.ContentType = reply.ContentType ?? "application/json";
            await http.Response.Body.WriteAsync(reply.Body);
        }
    }

    // ---- review -------------------------------------------------------------------------------

    // The harness answers for the plugin's whole corpus, so the plugin decides who may ask. The query
    // string goes to the harness as it came.
    private async Task ReviewAsync(HttpContext http, string path, bool file = false)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        if (!await MayReviewAsync(person, http))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status403Forbidden, "You may not review conversations.", HarnessErrors.Forbidden);
            return;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(
            HttpMethod.Get, path + http.Request.QueryString.Value, null, http.RequestAborted), file);
    }

    private async Task<bool> MayReviewAsync(PluginPerson person, HttpContext http)
    {
        foreach (var access in reviewAccess)
            if (!await access.MayReviewAsync(person, http))
                return false;

        return reviewAccess.Any();
    }

    // ---- speech -------------------------------------------------------------------------------

    private async Task SpeechCapabilitiesAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        await ForwardAsync(http, () => harness.ForwardAsync(HttpMethod.Get, HarnessRoutes.Speech, null, http.RequestAborted));
    }

    private async Task SpeechWakeAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        await ForwardAsync(http, () => harness.ForwardAsync(HttpMethod.Post, HarnessRoutes.SpeechWake, null, http.RequestAborted));
    }

    private async Task SpeechTranscribeAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var audio = await ReadBoundedAsync(http, SpeechLimits.MaxTranscribeBytes);
        if (audio is null)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.", HarnessErrors.BadRequest);
            return;
        }

        // The terms this person says are the plugin's to know; the harness composes them with the profile's.
        var header = await speech.VocabularyHeaderAsync(person, http.RequestAborted);
        var headers = header is null
            ? null
            : new Dictionary<string, string> { [HarnessRoutes.SpeechVocabularyHeader] = header };
        await ForwardAsync(http, () => harness.ForwardAsync(
            HttpMethod.Post, HarnessRoutes.SpeechTranscribe, audio, http.RequestAborted, "application/octet-stream", headers));
    }

    private async Task SpeechScanAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        var audio = await ReadBoundedAsync(http, SpeechLimits.MaxScanBytes);
        if (audio is null)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                $"A scan window is at most {SpeechLimits.MaxScanSeconds} seconds.", HarnessErrors.BadRequest);
            return;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(
            HttpMethod.Post, HarnessRoutes.SpeechScan, audio, http.RequestAborted, "application/octet-stream"));
    }

    private async Task SpeechSayAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        var json = await ReadBoundedAsync(http, 64 * 1024);
        if (json is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "That line is too long to say.", HarnessErrors.BadRequest);
            return;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(HttpMethod.Post, HarnessRoutes.SpeechSay, json, http.RequestAborted));
    }

    // The body, read with a hard ceiling rather than by trusting Content-Length. Null when it is longer.
    private static async Task<byte[]?> ReadBoundedAsync(HttpContext http, int max)
    {
        if (http.Request.ContentLength > max)
            return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0)
        {
            if (buffer.Length + read > max)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // ---- shared -------------------------------------------------------------------------------

    private async Task<PluginPerson?> SignedInAsync(HttpContext http)
    {
        PluginPerson? person;
        try
        {
            person = await people.ResolveAsync(http);
        }
        catch (PluginSignInException ex)
        {
            if (ex.Failure == PluginSignInFailure.Forbidden)
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, ex.Message, HarnessErrors.Forbidden);
            }
            else
            {
                logger.LogWarning("The plugin's sign-in could not vouch for {Path}: {Reason}", http.Request.Path.Value, ex.Message);
                await Refusals.WriteAsync(http.Response, StatusCodes.Status502BadGateway, ex.Message, "upstream-unavailable");
            }

            return null;
        }

        if (person is null || string.IsNullOrWhiteSpace(person.Subject))
        {
            http.Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
            await Refusals.WriteAsync(http.Response, StatusCodes.Status401Unauthorized, "Sign in to use the assistant.", "unauthorized");
            return null;
        }

        return person;
    }

    private Task RefuseAsync(HttpContext http, HarnessException ex)
    {
        if (Refusals.IsOperational(ex))
            logger.LogWarning("The harness could not serve {Path}: {Error}", http.Request.Path.Value, ex.Error);

        var (status, body) = Refusals.Describe(ex);
        return Refusals.WriteAsync(http.Response, status, body);
    }

    private static bool WantsStream(HttpContext http) =>
        http.Request.Headers.Accept.Any(v => v is not null && v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

    private static async Task<byte[]> ReadBytesAsync(HttpContext http)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        return buffer.ToArray();
    }

    private static async Task<T?> ReadAsync<T>(HttpContext http, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        var bytes = await ReadBytesAsync(http);
        if (bytes.Length == 0)
            return null;

        try
        {
            return JsonSerializer.Deserialize(bytes, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Task WriteJsonAsync<T>(
        HttpResponse response, int status, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, type)).AsTask();
    }
}
