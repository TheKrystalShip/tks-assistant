using System.Text.Json;
using System.Threading.Channels;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    PluginAsks asks,
    PluginPresence presence,
    PluginEventHub hub,
    ClientProfiles clientProfiles,
    PluginSpeech speech,
    IEnumerable<IPluginReviewAccess> reviewAccess,
    IEnumerable<IPluginTool> tools,
    TimeProvider clock,
    IOptions<AssistantPluginOptions> pluginOptions,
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

        Route(group, "PUT", "/profiles", RegisterClientProfileAsync);
        Route(group, "POST", "/turns/{turnId}/tools/{callId}", ClientToolResultAsync);
        Route(group, "POST", "/turns/{turnId}/tools/{callId}/progress", ClientToolProgressAsync);
        Route(group, "POST", "/turns/{turnId}/tools/{callId}/permission", ClientToolPermissionAsync);

        Route(group, "POST", "/confirm", ConfirmAsync);
        Route(group, "POST", "/turns/{turnId}/permissions/{requestId}", ReplyPermissionAsync);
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

    /// <summary>The largest body a relayed sync write takes: a page of entries with the attachments their turns name.</summary>
    private const int MaxSyncBodyBytes = 64 * 1024 * 1024;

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

        if (match.Capability is { } capability && !PluginCapabilities.Allows(pluginOptions.Value, person, capability))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status403Forbidden, "You may not do that here.", HarnessErrors.Forbidden);
            return;
        }

        if (match.PathFor(person.Subject) is not { } path)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
            return;
        }

        byte[]? body = null;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsDelete(http.Request.Method))
        {
            var syncs = match.Capability == HarnessCapabilities.Sync;
            if (syncs && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = MaxSyncBodyBytes;
            body = await ReadBoundedAsync(http, syncs ? MaxSyncBodyBytes : MaxPassedBodyBytes);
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

        var body = await ReadAsync(http, RelayJsonContext.Default.TurnBody);
        var resume = body?.Resume == true;
        var continuing = body?.Continue == true;
        if (body is null || (resume && continuing))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "a turn either resumes or continues, not both.", HarnessErrors.BadRequest);
            return;
        }

        var bare = resume || continuing;
        if (body is null
            || (bare
                ? !string.IsNullOrWhiteSpace(body.Prompt) || body.Answers is { Count: > 0 } || body.Attachments is { Count: > 0 }
                : string.IsNullOrWhiteSpace(body.Prompt) && body.Answers is not { Count: > 0 } && body.Attachments is not { Count: > 0 }))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                resume
                    ? "a resume carries no prompt, answers or attachments: the turn has its own."
                    : continuing
                        ? "a continuation carries no prompt, answers or attachments: the turn has its own."
                        : "prompt is required unless answers or attachments are given.",
                HarnessErrors.BadRequest);
            return;
        }

        if (body.Delivery is { } delivery && (!InputDeliveries.IsKnown(delivery) || bare))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                bare ? "a resume or continuation is delivered as it is." : "delivery is steer or queue.", HarnessErrors.BadRequest);
            return;
        }

        var conversationId = string.IsNullOrWhiteSpace(body.ConversationId) ? DefaultConversation : body.ConversationId;
        var ct = http.RequestAborted;

        string? clientProfile = null;
        if (!string.IsNullOrWhiteSpace(body.ProfileHash))
        {
            if (!pluginOptions.Value.ClientProfiles)
            {
                await Refusals.WriteAsync(
                    http.Response, StatusCodes.Status400BadRequest, "This assistant runs no profile of yours.", HarnessErrors.BadRequest);
                return;
            }

            // A profile the plugin does not hold for this person is one to register again, as after a harness restart.
            if (!clientProfiles.Holds(person.Subject, body.ProfileHash))
            {
                await Refusals.WriteAsync(
                    http.Response, StatusCodes.Status409Conflict, "That profile is not registered.", HarnessErrors.ProfileUnknown);
                return;
            }

            var problems = ClientTurnTerms.Problems(body, pluginOptions.Value);
            if (problems.Count > 0)
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, string.Join("; ", problems), HarnessErrors.BadRequest);
                return;
            }

            clientProfile = body.ProfileHash;
        }
        else if (ClientTurnTerms.FieldOnlyAClientTakes(body) is { } field)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                $"{field} is taken only on a turn under a profile you registered.", HarnessErrors.BadRequest);
            return;
        }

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
                    string.Equals(body.Style, "voice", StringComparison.OrdinalIgnoreCase) || body.Switches?.VoiceStyle == true,
                    context,
                    // Audio travels as frames, so only a caller reading the stream can be read to.
                    body.Speak == true && WantsStream(http),
                    SpeechFormats.IsKnown(body.SpeechFormat) ? body.SpeechFormat! : SpeechFormats.Wav,
                    body.Answers,
                    body.Attachments,
                    TimeZoneOf(http),
                    clientProfile,
                    clientProfile is null ? null : body.Context,
                    clientProfile is null ? null : body.Rules,
                    clientProfile is null ? null : body.Switches?.Think,
                    resume,
                    continuing,
                    body.Delivery),
                ct);
        }
        catch (HarnessException ex) when (clientProfile is not null && ex.IsProfileUnknown)
        {
            clientProfiles.Forget(person.Subject, clientProfile);
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status409Conflict, "That profile is not registered.", HarnessErrors.ProfileUnknown);
            return;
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

        // The conversation's inbox holds the message, for the turn running there or one after it: the caller is told so,
        // and follows that turn as it already does. A steer's answer is the running turn's reply.
        if (turn.Held is { } held)
        {
            if (WantsStream(http))
            {
                await SurfaceStream.StartAsync(http);
                await SurfaceStream.WriteTextAsync(http.Response, SurfaceStream.Encode(held), ct);
            }
            else
            {
                await WriteJsonAsync(http.Response, StatusCodes.Status202Accepted, held, Contracts.InputHeldFrame);
            }

            return;
        }

        if (WantsStream(http))
        {
            await StreamAsync(http, turn, after: 0);
            return;
        }

        // A caller that cannot stream waits for the reply; if it goes away the turn runs on, and its reply lands in
        // the conversation.
        using var present = presence.Enter(person.Subject);
        try
        {
            await turn.Completion.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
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
            }, RelayJsonContext.Default.TurnAnswerWire);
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
            await SurfaceStream.WriteAsync(http, stream, clientTools: false);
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
        // The stream shows the person every frame, an ask included, for as long as it is open.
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
            await SurfaceStream.WriteAsync(http, stream, turn.ClientTools);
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

    // The person's time zone as the caller names it on every call; a zone this host does not know is no zone.
    private static string? TimeZoneOf(HttpContext http) =>
        TksPrincipal.ZoneNamed(http.Request.Headers[TksPrincipal.TimeZoneHeader].ToString());

    // ---- client tools -------------------------------------------------------------------------

    // A profile of the caller's own, registered at the harness under the plugin's id. The turn that names its hash
    // runs with it, and the caller runs its tools.
    private async Task RegisterClientProfileAsync(HttpContext http)
    {
        if (!pluginOptions.Value.ClientProfiles)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is no such route.", HarnessErrors.NotFound);
            return;
        }

        if (await SignedInAsync(http) is not { } person)
            return;

        var profile = await ReadAsync(http, Contracts.PluginProfile);
        if (profile is null)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "A profile is required.", HarnessErrors.BadRequest);
            return;
        }

        try
        {
            // A client's profile interrupts its turn when a tool call of it does not answer, rather than telling the model.
            var registered = await harness.RegisterProfileAsync(
                profile with { Id = pluginOptions.Value.PluginId, ToolTimeout = ToolTimeouts.Interrupt }, http.RequestAborted);
            clientProfiles.Add(person.Subject, registered.Hash, pluginOptions.Value.MaxClientProfilesPerPerson);
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/json";
            await http.Response.Body.WriteAsync(
                JsonSerializer.SerializeToUtf8Bytes(registered, Contracts.ProfileRegistered), http.RequestAborted);
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.ProfileInvalid)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                string.Join("; ", ex.Problems), HarnessErrors.ProfileInvalid);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    }

    // The turn of the caller whose tools the caller runs; null, with the refusal written, for any other.
    private async Task<ActiveTurn?> ClientTurnAsync(HttpContext http, PluginPerson person)
    {
        if (turns.Find(Value(http, "turnId"), person.Subject) is { ClientTools: true } turn)
            return turn;

        await Refusals.WriteAsync(
            http.Response, StatusCodes.Status404NotFound, "Nothing of yours waits on that call.", HarnessErrors.TurnUnknown);
        return null;
    }

    // The caller's answer to a call of a tool of its profile. The plugin holds no code to undo a change a client
    // made, so the result carries none.
    private async Task ClientToolResultAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person || await ClientTurnAsync(http, person) is not { } turn)
            return;

        var result = await ReadAsync(http, Contracts.ToolResultPost);
        if (result is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "A result is required.", HarnessErrors.BadRequest);
            return;
        }

        await ClientCallAsync(
            http, () => harness.PostToolResultAsync(turn.TurnId, Value(http, "callId"), result with { Pending = null }, http.RequestAborted));
    }

    private async Task ClientToolProgressAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person || await ClientTurnAsync(http, person) is not { } turn)
            return;

        var progress = await ReadAsync(http, Contracts.ToolProgressPost);
        if (progress is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "A step is required.", HarnessErrors.BadRequest);
            return;
        }

        await ClientCallAsync(
            http, () => harness.PostToolProgressAsync(turn.TurnId, Value(http, "callId"), progress.Text, http.RequestAborted));
    }

    // A running call of the caller's tool asks whether it may go on. An answer of `ask` is the person's to give on
    // the permission route, and the reply follows on the turn's stream.
    private async Task ClientToolPermissionAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person || await ClientTurnAsync(http, person) is not { } turn)
            return;

        var ask = await ReadAsync(http, Contracts.PermissionAskPost);
        if (ask is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "An ask is required.", HarnessErrors.BadRequest);
            return;
        }

        try
        {
            var decision = await harness.AskPermissionAsync(turn.TurnId, Value(http, "callId"), ask, http.RequestAborted);
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/json";
            await http.Response.Body.WriteAsync(
                JsonSerializer.SerializeToUtf8Bytes(decision, Contracts.PermissionDecision), http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    }

    private async Task ClientCallAsync(HttpContext http, Func<Task> send)
    {
        try
        {
            await send();
            http.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    }

    // ---- asks ---------------------------------------------------------------------------------

    // The person's answer to an ask of one of their turns. The plugin notes who answered, resolved from the
    // session this request carries, before it relays the answer, so the waiting call goes on as them.
    private async Task ReplyPermissionAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var turnId = (string?)http.Request.RouteValues["turnId"] ?? "";
        var requestId = (string?)http.Request.RouteValues["requestId"] ?? "";
        var body = await ReadAsync(http, RelayJsonContext.Default.PermissionReplyBody);
        var reply = body?.Reply?.Trim().ToLowerInvariant();
        if (reply is null || !PermissionReplies.All.Contains(reply))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "An answer is required: once, always or reject.", HarnessErrors.BadRequest);
            return;
        }

        if (turns.Find(turnId, person.Subject) is null || !asks.Answering(requestId, person, fromNotification: false))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status404NotFound, "Nothing of yours waits on that answer.", HarnessErrors.PermissionUnknown);
            return;
        }

        try
        {
            await harness.ReplyPermissionAsync(
                person.Subject, turnId, requestId,
                new PermissionReplyPost { Reply = reply, Message = string.IsNullOrWhiteSpace(body!.Message) ? null : body.Message.Trim() },
                http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }

        asks.Answered(requestId, reply);

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // ---- changes ------------------------------------------------------------------------------

    private async Task ConfirmAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, RelayJsonContext.Default.ConfirmBody);
        var decision = body?.Decision?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(body?.Handle) || decision is not ("keep" or "undo"))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "A handle and a decision are required: keep or undo.", HarnessErrors.BadRequest);
            return;
        }

        // A change waits however long the person takes, so the plugin may have restarted since it was made: the
        // harness keeps it with the conversation, and it is held again from there.
        if (confirmationBook.Peek(body.Handle) is null && !string.IsNullOrWhiteSpace(body.ConversationId))
            await RestoreAsync(person, body.ConversationId, body.Handle, http.RequestAborted);

        // Only the person it was made for can decide, and a handle presented by anybody else is left standing:
        // consuming it would let a wrong guess decide a change somebody is about to undo.
        var claim = confirmationBook.Claim(body.Handle, person.Subject, out var action);
        switch (claim)
        {
            case ClaimOutcome.Unknown:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is nothing waiting under that handle.", "confirmation-unknown");
                return;
            case ClaimOutcome.NotYours:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "That change is waiting on somebody else.", "forbidden");
                return;
            case ClaimOutcome.Handled:
                await Refusals.WriteAsync(http.Response, StatusCodes.Status409Conflict, "That change has already been decided.", "confirmation-handled");
                return;
        }

        // Keeping runs nothing; undoing runs the held code.
        if (decision == "keep")
        {
            await confirmations.KeepAsync(action!);
            var kept = new ConfirmResultFrame
            {
                Handle = action!.Handle,
                Decision = decision,
                Status = ConfirmationStatuses.Kept,
                Success = true,
                Text = "Kept.",
            };
            if (WantsStream(http))
            {
                await SurfaceStream.StartAsync(http);
                await SurfaceStream.WriteFrameAsync(http.Response, kept, http.RequestAborted);
            }
            else
                await WriteJsonAsync(http.Response, StatusCodes.Status200OK, kept, RelayJsonContext.Default.ConfirmResultFrame);
            return;
        }

        // An undo streams when asked to, because it can be slow and silent and buffered into one response that
        // silence is what an idle-connection reaper drops. Everything that can refuse is decided above, so a
        // stale handle is a plain 4xx and never a 200 with a failure inside.
        if (WantsStream(http))
            await StreamUndoAsync(http, action!, person);
        else
            await WriteUndoneAsync(http, action!, await confirmations.UndoAsync(action!, person, progress: null));
    }

    // A change of the person's conversation that the harness keeps and this plugin no longer holds, held again
    // with the code its tool reverses it with; null when there is none or no tool for it.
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
        return confirmationBook.Restore(person, conversationId, tool.Name, change.Confirmation, run => tool.ReverseAsync(payload, run));
    }

    private async Task StreamUndoAsync(HttpContext http, HeldAction action, PluginPerson person)
    {
        var ct = http.RequestAborted;
        var steps = Channel.CreateUnbounded<string>();
        var work = confirmations.UndoAsync(action, person, text => steps.Writer.WriteAsync(text).AsTask());
        _ = work.ContinueWith(_ => steps.Writer.TryComplete(), TaskScheduler.Default);

        try
        {
            await SurfaceStream.StartAsync(http);
            while (true)
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quiet.CancelAfter(Keepalive);
                try
                {
                    if (!await steps.Reader.WaitToReadAsync(quiet.Token))
                        break;
                    while (steps.Reader.TryRead(out var step))
                        await SurfaceStream.WriteFrameAsync(http.Response, new ConfirmProgressFrame { Label = step }, ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await SurfaceStream.WriteTextAsync(http.Response, ": keepalive\n\n", ct);
                }
            }

            await SurfaceStream.WriteFrameAsync(http.Response, ResultOf(action, await work), ct);
        }
        catch (OperationCanceledException)
        {
            // The caller went away. The undo goes on running and its end is recorded all the same.
        }
        catch (IOException)
        {
        }
    }

    private Task WriteUndoneAsync(HttpContext http, HeldAction action, ConfirmedOutcome outcome) =>
        WriteJsonAsync(http.Response, StatusCodes.Status200OK, ResultOf(action, outcome), RelayJsonContext.Default.ConfirmResultFrame);

    private static ConfirmResultFrame ResultOf(HeldAction action, ConfirmedOutcome outcome) => new()
    {
        Handle = action.Handle,
        Decision = "undo",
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

            // Each item is a block ready to write; null is a comment line. The harness's events and the plugin's
            // own meet here, so one writer owns the response.
            var merged = Channel.CreateUnbounded<string?>();
            var relay = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in stream.ReadAsync(ct))
                    {
                        if (frame is HeartbeatFrame)
                            merged.Writer.TryWrite(null);
                        else if (SurfaceStream.Project(frame, clientTools: false) is { } shown)
                            merged.Writer.TryWrite(SurfaceStream.Encode(shown));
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
                        merged.Writer.TryWrite(SurfaceStream.Encode(frame));
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            try
            {
                await SurfaceStream.StartAsync(http);
                await foreach (var frame in merged.Reader.ReadAllAsync(ct))
                {
                    await SurfaceStream.WriteTextAsync(http.Response, frame ?? ": keepalive\n\n", ct);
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

        var body = await ReadAsync(http, RelayJsonContext.Default.CompactBody);
        var route = HarnessRoutes.Compact(person.Subject, Value(http, "id"));

        Task<HarnessReply> Compact(string hash) => harness.ForwardAsync(
            HttpMethod.Post, route, JsonSerializer.SerializeToUtf8Bytes(new CompactRequest { ProfileHash = hash }, Contracts.CompactRequest),
            http.RequestAborted);

        if (string.IsNullOrWhiteSpace(body?.ProfileHash))
        {
            await ForwardAsync(http, () => registration.WithProfileAsync(Compact, http.RequestAborted));
            return;
        }

        // A client's conversation is compacted under the profile it runs under, which the person registered here.
        if (!pluginOptions.Value.ClientProfiles)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "This assistant runs no profile of yours.", HarnessErrors.BadRequest);
            return;
        }

        if (!clientProfiles.Holds(person.Subject, body.ProfileHash))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status409Conflict, "That profile is not registered.", HarnessErrors.ProfileUnknown);
            return;
        }

        HarnessReply reply;
        try
        {
            reply = await Compact(body.ProfileHash);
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

        if (!reply.IsSuccess && HarnessClient.Refusal(reply.Status, reply.Body).IsProfileUnknown)
        {
            clientProfiles.Forget(person.Subject, body.ProfileHash);
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status409Conflict, "That profile is not registered.", HarnessErrors.ProfileUnknown);
            return;
        }

        await ForwardAsync(http, () => Task.FromResult(reply));
    }

    private async Task CommandAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, RelayJsonContext.Default.CommandBody);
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
            http.Response, StatusCodes.Status200OK, ToolCatalogView.Of(registration.Profile), RelayJsonContext.Default.ToolList);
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
        await WriteJsonAsync(http.Response, StatusCodes.Status200OK, skills, RelayJsonContext.Default.SkillList);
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
        var (person, refusal) = await SignInRefusals.ResolveAsync(http, people, logger);
        if (refusal is { } refused)
        {
            await refused.WriteAsync(http.Response);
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
