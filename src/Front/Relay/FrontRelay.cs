using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Push;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// The routes a product site's chat calls (<c>reference/assistant-wire-contract.md</c>). Each resolves the caller, who opens
/// one agent and no other, then acts on the harness for that person's subject and that agent: the harness files conversations and memory under both, so a path can
/// only reach the caller's own.
/// </summary>
internal sealed class FrontRelay(
    ICallers callers,
    HarnessClient harness,
    IOptions<FrontOptions> options,
    PersonWatcher watcher,
    Notices notices,
    PresenceBook presence,
    FrontEventHub hub,
    AcpLinks acp,
    IHostApplicationLifetime lifetime,
    TimeProvider clock,
    ILogger<FrontRelay> logger)
{
    private const string DefaultConversation = "default";

    /// <summary>How long a stream may be silent before it carries a comment line, so no idle reaper drops the socket.</summary>
    private static readonly TimeSpan Keepalive = TimeSpan.FromSeconds(15);

    /// <summary>The largest body a relayed route takes; the harness's own routes of this kind take small JSON.</summary>
    private const int MaxJsonBytes = 1024 * 1024;

    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    public void Map(IEndpointRouteBuilder routes)
    {
        foreach (var route in RelayRoutes.All)
            routes.MapMethods(route.Pattern, [route.Method], Authed((http, caller) => RelayAsync(http, caller, route)));

        Map(routes, "GET", "/agent", AgentAsync);
        routes.MapMethods("/holdings", ["GET"], AuthedBy(callers.SignInForHoldingsAsync, HoldingsAsync));
        routes.MapMethods("/holdings", ["DELETE"], AuthedBy(callers.SignInForHoldingsAsync, DeleteHoldingsAsync));
        Map(routes, "POST", "/turn", TurnAsync);
        Map(routes, "GET", "/turns/{turnId}/events", TurnEventsAsync);
        Map(routes, "DELETE", "/turns/{turnId}", CancelTurnAsync);
        Map(routes, "POST", "/turns/{turnId}/permissions/{requestId}", ReplyPermissionAsync);
        Map(routes, "POST", "/confirm", ConfirmAsync);
        Map(routes, "GET", "/events", PersonEventsAsync);
        Map(routes, "POST", "/acp", AcpOpenAsync);
        // Signed by the ticket in its address, and answered by the same path.
        routes.MapMethods("/acp", ["GET"], acp.ServeAsync);
        Map(routes, "POST", "/commands/{name}", CommandAsync);
        Map(routes, "PUT", "/voice", VoiceOpenAsync);
        Map(routes, "POST", "/voice/utterances", VoiceUtteranceAsync);
        Map(routes, "POST", "/speech/transcribe", SpeechTranscribeAsync);
        Map(routes, "POST", "/speech/scan", SpeechScanAsync);
        Map(routes, "POST", "/speech/say", SpeechSayAsync);
    }

    private void Map(IEndpointRouteBuilder routes, string method, string pattern, Func<HttpContext, Caller, Task> handler) =>
        routes.MapMethods(pattern, [method], Authed(handler));

    /// <summary>
    /// Signs the caller in and notes that they are to be followed, then runs
    /// <paramref name="handler"/>. A sign-in or a harness that refuses is the answer.
    /// </summary>
    public RequestDelegate Authed(Func<HttpContext, Caller, Task> handler) => AuthedBy(SignInAsync, handler);

    private RequestDelegate AuthedBy(Func<HttpContext, Task<Caller>> signIn, Func<HttpContext, Caller, Task> handler) => async http =>
    {
        try
        {
            var caller = await signIn(http);
            await handler(http, caller);
        }
        catch (SignInException ex)
        {
            await Refusals.WriteAsync(http.Response, ex);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    };

    /// <summary>The caller a request is from, as the front signs people in.</summary>
    public async Task<Caller> SignInAsync(HttpContext http)
    {
        var caller = await callers.SignInAsync(http);
        watcher.Seen(caller.Agent, caller.Subject);
        return caller;
    }

    // ---- the caller's agent -------------------------------------------------------------------

    // What the harness holds of the agent the caller's site reaches, and nothing of any other agent: what a site's chat reads
    // of the assistant it talks to. Why the harness's last read of the definition failed is the operators', so it is left out.
    private async Task AgentAsync(HttpContext http, Caller caller)
    {
        var list = await harness.AgentsAsync(http.RequestAborted);
        if (list.Agents.FirstOrDefault(a => a.Id == caller.Agent) is not { } agent)
            throw new HarnessException(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, $"The harness does not serve {caller.Agent}.");
        await WriteJsonAsync(http.Response, StatusCodes.Status200OK, agent with { Problem = null }, Contracts.AgentInfo);
    }

    // ---- what is kept of the caller -------------------------------------------------------------

    private Task HoldingsAsync(HttpContext http, Caller caller) =>
        ForwardAsync(http, () => harness.ForwardAsync(caller.Agent, HttpMethod.Get, HarnessRoutes.Holdings(caller.Subject), null, "application/json", http.RequestAborted, null));

    // All of it, at the harness and here. A delete the page stops waiting for is finished all the same; one that fails may be sent
    // again, and finds what was left.
    private async Task DeleteHoldingsAsync(HttpContext http, Caller caller)
    {
        if (!caller.MayDelete)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "What this assistant keeps is not yours to delete here.", HarnessErrors.Forbidden);
            return;
        }

        await ForwardAsync(http, async () =>
        {
            var reply = await harness.ForwardAsync(caller.Agent, HttpMethod.Delete, HarnessRoutes.Holdings(caller.Subject), null, "application/json", CancellationToken.None, null);
            if (reply.IsSuccess)
            {
                notices.Forget(caller.Agent, caller.Subject);
                watcher.Forget(caller.Agent, caller.Subject);
                logger.LogInformation("Everything kept of a person by {Agent} was deleted, as they asked", caller.Agent);
            }

            return reply;
        });
    }

    // ---- relayed routes -----------------------------------------------------------------------

    private async Task RelayAsync(HttpContext http, Caller caller, RelayRoute route)
    {
        if (route.Gate == Gate.Draw && !caller.MayDraw)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "You may not draw pictures here.", HarnessErrors.Forbidden);
            return;
        }

        if (route.Gate == Gate.Review && !caller.MayReview)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "You may not review conversations.", HarnessErrors.Forbidden);
            return;
        }

        if (route.Gate == Gate.Models && !caller.MaySeeModels)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status403Forbidden, "Only the host's operators may see the assistant's models, manage its knowledge and switch its tools.",
                HarnessErrors.Forbidden);
            return;
        }

        // A route that names its agent acts for that agent, as an operator's view of every agent does.
        var agent = caller.Agent;
        if (route.AgentValue is { } agentValue)
        {
            if (http.Request.RouteValues.TryGetValue(agentValue, out var named) && named?.ToString() is { Length: > 0 } name)
            {
                agent = name;
            }
            else
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
                return;
            }
        }

        if (PathOf(route.Harness, caller.Subject, http.Request.RouteValues) is not { } path)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
            return;
        }

        byte[]? body = null;
        var contentType = "application/json";
        if (route.Shape == Shape.Upload)
        {
            // The host's own request limit is lower than an upload may be, and the read below is the bound.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = null;
            body = await ReadBoundedAsync(http, route.MaxBytes);
            if (body is null)
            {
                await Refusals.WriteAsync(
                    http.Response, StatusCodes.Status413PayloadTooLarge,
                    $"That file is larger than the {route.MaxBytes / (1024 * 1024)} MB a file may be.", HarnessErrors.AttachmentRefused);
                return;
            }

            contentType = "application/octet-stream";
        }
        else if (!HttpMethods.IsGet(route.Method) && !HttpMethods.IsDelete(route.Method))
        {
            body = await ReadBoundedAsync(http, MaxJsonBytes);
            if (body is null)
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status413PayloadTooLarge, "That request is too large.", HarnessErrors.BadRequest);
                return;
            }

            if (body.Length == 0 && route.Shape == Shape.JsonOrEmpty)
                body = "{}"u8.ToArray();
        }

        var query = http.Request.QueryString.Value;
        await ForwardAsync(
            http,
            async () =>
            {
                var reply = await harness.ForwardAsync(agent, new HttpMethod(route.Method), path + query, body, contentType, http.RequestAborted,
                    route.Gate == Gate.Models ? caller.Subject : null);
                // What was told of a conversation goes with it.
                if (reply.IsSuccess && route is { Method: "DELETE", Pattern: "/conversations/{id}" })
                    notices.Forget(agent, caller.Subject, http.Request.RouteValues["id"]!.ToString());
                return reply;
            },
            file: route.Shape == Shape.Download);

        // The knowledge, the tool switches and the hooks reach every person's conversations with the agent, so who changed them is in
        // the journal.
        if ((route.Harness.StartsWith("/knowledge", StringComparison.Ordinal) || route.Harness.StartsWith("/tools/switches", StringComparison.Ordinal)
             || route.Harness.StartsWith("/hooks", StringComparison.Ordinal))
            && route.Method != "GET"
            && http.Response.StatusCode < StatusCodes.Status400BadRequest)
            logger.LogInformation(
                "{Subject} changed {Agent}: {Method} {Path}", caller.Subject, agent, route.Method, path);
    }

    // The harness's path for a route: the person's subject for {me}, the request's own values for the rest.
    internal static string? PathOf(string template, string subject, RouteValueDictionary values)
    {
        var path = new StringBuilder();
        foreach (var segment in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path.Append('/');
            if (segment[0] != '{')
            {
                path.Append(segment);
                continue;
            }

            var name = segment[1..^1];
            var value = name == "me" ? subject : values.TryGetValue(name, out var given) ? given?.ToString() : null;
            if (string.IsNullOrEmpty(value) || value is "." or "..")
                return null;
            path.Append(Uri.EscapeDataString(value));
        }

        return path.ToString();
    }

    // ---- turns --------------------------------------------------------------------------------

    private async Task TurnAsync(HttpContext http, Caller caller)
    {
        var body = await ReadAsync(http, FrontJsonContext.Default.TurnBody);
        var resume = body?.Resume == true;
        var continuing = body?.Continue == true;
        if (body is null || (resume && continuing))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "a turn either resumes or continues, not both.", HarnessErrors.BadRequest);
            return;
        }

        var bare = resume || continuing;
        if (bare
                ? !string.IsNullOrWhiteSpace(body.Prompt) || body.Answers is { Count: > 0 } || body.Attachments is { Count: > 0 }
                : string.IsNullOrWhiteSpace(body.Prompt) && body.Answers is not { Count: > 0 } && body.Attachments is not { Count: > 0 })
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                bare
                    ? "a resume or a continuation carries no prompt, answers or attachments: the turn has its own."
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

        if (body.RewindThrough is { } through && (through < 0 || bare))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                bare ? "a resume or continuation is not a rewind." : "rewindThrough is the recordId of the last turn kept, or 0 to keep none.",
                HarnessErrors.BadRequest);
            return;
        }

        var wantsStream = WantsStream(http);
        var request = new TurnRequest
        {
            MessageId = string.IsNullOrWhiteSpace(body.MessageId) ? Guid.NewGuid().ToString("N") : body.MessageId,
            ConversationId = string.IsNullOrWhiteSpace(body.ConversationId) ? DefaultConversation : body.ConversationId,
            Person = new TurnPerson { Subject = caller.Subject, DisplayName = caller.DisplayName },
            Prompt = body.Prompt ?? "",
            Resume = resume,
            Continue = continuing,
            Answers = body.Answers,
            Attachments = body.Attachments,
            Switches = new TurnSwitches { VoiceStyle = string.Equals(body.Style, "voice", StringComparison.OrdinalIgnoreCase) ? true : null },

            // Audio travels as frames, so only a caller reading the stream can be read to.
            Speak = body.Speak == true && wantsStream,
            SpeechFormat = SpeechFormats.IsKnown(body.SpeechFormat) ? body.SpeechFormat! : SpeechFormats.Wav,
            MayDraw = caller.MayDraw,
            MayManageKnowledge = caller.MaySeeModels,
            TimeZone = TimeZoneOf(http),
            Delivery = body.Delivery,
            RewindThrough = body.RewindThrough,
        };

        var stream = await harness.OpenTurnAsync(caller.Agent, request, http.RequestAborted);
        await using (stream)
        {
            using var present = presence.Enter(caller.Agent, caller.Subject);
            if (wantsStream)
            {
                await SurfaceStream.WriteAsync(http, stream);
                return;
            }

            await AnswerBufferedAsync(http, caller, stream);
        }
    }

    // A caller that cannot stream waits for the reply. If it goes away its turn goes on.
    private async Task AnswerBufferedAsync(HttpContext http, Caller caller, HarnessFrameStream stream)
    {
        try
        {
            await foreach (var frame in stream.ReadAsync(http.RequestAborted))
            {
                switch (frame)
                {

                    case InputHeldFrame held:
                        await WriteJsonAsync(http.Response, StatusCodes.Status202Accepted, held, Contracts.InputHeldFrame);
                        return;

                    case TurnFinalFrame final:
                        await WriteJsonAsync(
                            http.Response, StatusCodes.Status200OK,
                            new TurnAnswerBody { Text = final.Text, CompletedAt = clock.GetUtcNow(), Usage = final.Usage, TurnId = final.RecordId },
                            FrontJsonContext.Default.TurnAnswerBody);
                        return;

                    case TurnErrorFrame { Code: "cancelled" }:
                        await Refusals.WriteAsync(http.Response, StatusCodes.Status409Conflict, "The turn was cancelled.", "cancelled");
                        return;

                    case TurnErrorFrame error:
                        await Refusals.WriteAsync(http.Response, StatusCodes.Status502BadGateway, error.Message, error.Code);
                        return;
                }
            }

            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status502BadGateway, "The connection to the assistant was lost.", "assistant_failed");
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // A buffered caller that goes away leaves its turn running (decisions/0133): the work goes on, and the
            // person finds its answer in the conversation.
        }
    }

    private async Task TurnEventsAsync(HttpContext http, Caller caller)
    {
        using var present = presence.Enter(caller.Agent, caller.Subject);
        var stream = await harness.FollowTurnAsync(
            caller.Agent, caller.Subject, Value(http, "turnId"), AfterOf(http), http.RequestAborted);
        await using (stream)
            await SurfaceStream.WriteAsync(http, stream);
    }

    private async Task CancelTurnAsync(HttpContext http, Caller caller)
    {
        await harness.CancelTurnAsync(caller.Agent, caller.Subject, Value(http, "turnId"), http.RequestAborted);
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static string? TimeZoneOf(HttpContext http) =>
        http.Request.Headers["X-Time-Zone"].ToString().Trim() is { Length: > 0 and <= 64 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _) ? id : null;

    private static long AfterOf(HttpContext http) =>
        Math.Max(0, http.Request.Query.TryGetValue("after", out var query) && long.TryParse(query, out var fromQuery)
            ? fromQuery
            : long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var fromHeader) ? fromHeader : 0);

    // ---- the agent client protocol ------------------------------------------------------------

    private async Task AcpOpenAsync(HttpContext http, Caller caller)
    {
        if (await ReadAsync(http, FrontJsonContext.Default.AcpOpenBody) is not { Received: >= 0 } body)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "The body names a link and the messages received on it.", HarnessErrors.BadRequest);
            return;
        }

        await WriteJsonAsync(
            http.Response, StatusCodes.Status200OK,
            await acp.OpenAsync(caller, body, TimeZoneOf(http), http.Request.Headers.Origin.ToString()), FrontJsonContext.Default.AcpOpened);
    }

    // ---- asks ---------------------------------------------------------------------------------

    private async Task ReplyPermissionAsync(HttpContext http, Caller caller)
    {
        var turnId = Value(http, "turnId");
        var requestId = Value(http, "requestId");
        var body = await ReadAsync(http, FrontJsonContext.Default.PermissionReplyBody);
        var reply = body?.Reply?.Trim().ToLowerInvariant();
        if (reply is null || !PermissionReplies.All.Contains(reply))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "An answer is required: once, always or reject.", HarnessErrors.BadRequest);
            return;
        }

        // The harness refuses an ask that is not the person's or was answered; the answer records the site it came through.
        var site = options.Value.Agents[caller.Agent].SiteName;
        await harness.ReplyPermissionAsync(
            caller.Agent, caller.Subject, turnId, requestId,
            new PermissionReplyPost
            {
                Reply = reply,
                Message = string.IsNullOrWhiteSpace(body!.Message) ? null : body.Message.Trim(),
                Source = string.IsNullOrWhiteSpace(site) ? null : site,
            },
            http.RequestAborted);
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // ---- changes ------------------------------------------------------------------------------

    private async Task ConfirmAsync(HttpContext http, Caller caller)
    {
        var body = await ReadAsync(http, FrontJsonContext.Default.ConfirmBody);
        var decision = body?.Decision?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(body?.Handle) || string.IsNullOrWhiteSpace(body.ConversationId)
            || decision is not (ConfirmationDecisions.Keep or ConfirmationDecisions.Undo))
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                "A handle, a conversation and a decision are required: keep or undo.", HarnessErrors.BadRequest);
            return;
        }

        var ct = http.RequestAborted;

        // Keeping runs nothing. An undo is run by the harness, as the person, and can be slow and silent, so it streams
        // when asked to: buffered into one response that silence is what an idle-connection reaper drops.
        if (decision == ConfirmationDecisions.Undo)
            hub.Publish(caller.Agent, caller.Subject, SurfaceStream.Encode(
                new ConfirmationRunningFrame { ConversationId = body.ConversationId, Handle = body.Handle }));

        var work = DecideAsync(caller, body.ConversationId, body.Handle, decision, TimeZoneOf(http));
        if (!WantsStream(http))
        {
            await WriteConfirmationAsync(http, await work);
            return;
        }

        try
        {
            await SurfaceStream.StartAsync(http);
            while (!work.IsCompleted)
                if (await Task.WhenAny(work, Task.Delay(Keepalive, clock, ct)) != work)
                    await SurfaceStream.WriteTextAsync(http.Response, ": keepalive\n\n", ct);

            var decided = await work;
            await SurfaceStream.WriteTextAsync(
                http.Response, decided.Result is { } result ? SurfaceStream.Encode(result) : ErrorBlock(decided), ct);
        }
        catch (OperationCanceledException)
        {
            // The caller went away. The undo goes on running and the harness records its end all the same.
        }
        catch (IOException)
        {
        }
    }

    private static string ErrorBlock(Decided decided) =>
        SurfaceStream.Encode(new ConfirmResultFrame { Status = ConfirmationStatuses.Failed, Text = decided.Refusal!.Error });

    // What the harness answered to a decision: the result, or the refusal with its status.
    private sealed record Decided(int Status, ConfirmResultFrame? Result, RefusalBody? Refusal);

    private async Task<Decided> DecideAsync(Caller caller, string conversationId, string handle, string decision, string? timeZone)
    {
        try
        {
            var resolution = await harness.DecideChangeAsync(caller.Agent, caller.Subject, conversationId, handle, decision, timeZone, CancellationToken.None);
            var undone = resolution.Status == ConfirmationStatuses.Undone;
            return new Decided(StatusCodes.Status200OK, new ConfirmResultFrame
            {
                Handle = handle,
                Decision = decision,
                Status = resolution.Status,
                Success = resolution.Status is ConfirmationStatuses.Kept or ConfirmationStatuses.Undone,
                Text = resolution.Result is { Length: > 0 } said ? said
                    : decision == ConfirmationDecisions.Keep ? "Kept."
                    : undone ? "Undone." : "The change could not be undone.",
            }, null);
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.ConfirmationUnknown)
        {
            return new Decided(StatusCodes.Status404NotFound, null, new RefusalBody("There is nothing waiting under that handle.", "confirmation-unknown"));
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.ConfirmationHandled)
        {
            return new Decided(StatusCodes.Status409Conflict, null, new RefusalBody("That change was already decided.", "confirmation-handled"));
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.ConfirmationForeign)
        {
            return new Decided(StatusCodes.Status403Forbidden, null, new RefusalBody("That change is not yours to decide.", HarnessErrors.ConfirmationForeign));
        }
        catch (HarnessException ex)
        {
            logger.LogWarning("A change could not be decided: {Error}", ex.Error);
            var (status, body) = Refusals.Describe(ex);
            return new Decided(status, null, body);
        }
    }

    private static async Task WriteConfirmationAsync(HttpContext http, Decided decided)
    {
        if (decided.Result is { } result)
            await WriteJsonAsync(http.Response, StatusCodes.Status200OK, result, FrontJsonContext.Default.ConfirmResultFrame);
        else
            await Refusals.WriteAsync(http.Response, decided.Status, decided.Refusal!);
    }

    // ---- person events ------------------------------------------------------------------------

    private async Task PersonEventsAsync(HttpContext http, Caller caller)
    {
        var ct = http.RequestAborted;
        using var present = presence.Enter(caller.Agent, caller.Subject);
        var stream = await harness.FollowPersonAsync(caller.Agent, caller.Subject, AfterOf(http), watch: false, ct);
        await using (stream)
        {
            using var follower = hub.Follow(caller.Agent, caller.Subject);

            // A person's events have no end, so the stream ends with the first that goes: its reader, the harness's stream, or the
            // front, whose server would wait for it. The reader opens another from the last id it saw. A turn's stream is waited for.
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);

            // Each item is a block ready to write; null is a comment line. The harness's events and the front's own meet
            // here, so one writer owns the response.
            var merged = Channel.CreateUnbounded<string?>();
            var relay = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in stream.ReadAsync(ending.Token))
                    {
                        if (frame is HeartbeatFrame)
                            merged.Writer.TryWrite(null);
                        else if (SurfaceStream.Project(frame) is { } shown)
                            merged.Writer.TryWrite(SurfaceStream.Encode(shown));
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                }
                finally
                {
                    merged.Writer.TryComplete();
                    await ending.CancelAsync();
                }
            }, CancellationToken.None);
            var own = Task.Run(async () =>
            {
                try
                {
                    await foreach (var block in follower.Blocks.ReadAllAsync(ending.Token))
                        merged.Writer.TryWrite(block);
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            try
            {
                await SurfaceStream.StartAsync(http);
                await foreach (var block in merged.Reader.ReadAllAsync(ct))
                    await SurfaceStream.WriteTextAsync(http.Response, block ?? ": keepalive\n\n", ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            finally
            {
                await ending.CancelAsync();
                await Task.WhenAll(relay, own);
            }
        }
    }

    // ---- commands and speech ------------------------------------------------------------------

    private async Task CommandAsync(HttpContext http, Caller caller)
    {
        var body = await ReadAsync(http, FrontJsonContext.Default.CommandBody);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new CommandRequest { Subject = caller.Subject, ConversationId = body?.ConversationId, Argument = body?.Argument },
            Contracts.CommandRequest);
        await ForwardAsync(
            http,
            () => harness.ForwardAsync(
                caller.Agent, HttpMethod.Post, "/commands/" + Uri.EscapeDataString(Value(http, "name")), json, "application/json", http.RequestAborted));
    }

    // Opens the signed-in person's voice session. What a typed turn takes from the person's tokens (drawing, managing the
    // knowledge, their name) is set here from the same, over whatever the page sent.
    private async Task VoiceOpenAsync(HttpContext http, Caller caller)
    {
        var body = await ReadAsync(http, Contracts.VoiceOpen);
        if (body is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The body is not a voice session to open.", HarnessErrors.BadRequest);
            return;
        }

        body.MayDraw = caller.MayDraw;
        body.MayManageKnowledge = caller.MaySeeModels;
        body.DisplayName = caller.DisplayName;
        var json = JsonSerializer.SerializeToUtf8Bytes(body, Contracts.VoiceOpen);
        await ForwardAsync(
            http,
            () => harness.ForwardAsync(
                caller.Agent, HttpMethod.Put, HarnessRoutes.Voice(caller.Subject), json, "application/json", http.RequestAborted));
    }

    // An utterance of the signed-in person's voice session: a recording or a JSON text or settle, sent as it came with the live
    // vocabulary, the utterance it continues and whether the page is muted, to the session of that person and no other.
    private async Task VoiceUtteranceAsync(HttpContext http, Caller caller)
    {
        var body = await ReadBoundedAsync(http, SpeechLimits.MaxTranscribeBytes);
        if (body is null)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest,
                $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.", HarnessErrors.BadRequest);
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (http.Request.Headers[HarnessRoutes.SpeechVocabularyHeader].ToString() is { Length: > 0 } vocabulary)
            headers[HarnessRoutes.SpeechVocabularyHeader] = vocabulary;
        if (http.Request.Headers[HarnessRoutes.VoiceContinuesHeader].ToString() is { Length: > 0 } continues)
            headers[HarnessRoutes.VoiceContinuesHeader] = continues;
        if (http.Request.Headers[HarnessRoutes.VoiceMutedHeader].ToString() is { Length: > 0 } muted)
            headers[HarnessRoutes.VoiceMutedHeader] = muted;

        await ForwardAsync(
            http,
            () => harness.ForwardAsync(
                caller.Agent, HttpMethod.Post, HarnessRoutes.VoiceUtterances(caller.Subject), body,
                http.Request.ContentType ?? "application/json", http.RequestAborted, headers: headers));
    }

    private Task SpeechTranscribeAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(
            http, caller, "/speech/transcribe", SpeechLimits.MaxTranscribeBytes,
            $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.", "application/octet-stream");

    private Task SpeechScanAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(
            http, caller, "/speech/scan", SpeechLimits.MaxScanBytes,
            $"A scan window is at most {SpeechLimits.MaxScanSeconds} seconds.", "application/octet-stream");

    private Task SpeechSayAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(http, caller, "/speech/say", 64 * 1024, "That line is too long to say.", "application/json");

    private async Task SpeechBodyAsync(HttpContext http, Caller caller, string path, int max, string tooLarge, string contentType)
    {
        var body = await ReadBoundedAsync(http, max);
        if (body is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, tooLarge, HarnessErrors.BadRequest);
            return;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(caller.Agent, HttpMethod.Post, path, body, contentType, http.RequestAborted));
    }

    // ---- shared -------------------------------------------------------------------------------

    private static string Value(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString() ?? "";

    /// <summary>
    /// Answers what the harness answered. A <paramref name="file"/> is an attachment's or a picture's bytes: it never changes
    /// under its address, and a browser takes it as the type it is named and nothing else.
    /// </summary>
    private async Task ForwardAsync(HttpContext http, Func<Task<HarnessReply>> send, bool file = false)
    {
        var reply = await send();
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

    private Task RefuseAsync(HttpContext http, HarnessException ex)
    {
        if (Refusals.IsOperational(ex))
            logger.LogWarning("The harness could not serve {Path}: {Error}", http.Request.Path.Value, ex.Error);

        var (status, body) = Refusals.Describe(ex);
        return Refusals.WriteAsync(http.Response, status, body);
    }

    private static bool WantsStream(HttpContext http) =>
        http.Request.Headers.Accept.Any(v => v is not null && v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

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

    private static async Task<T?> ReadAsync<T>(HttpContext http, JsonTypeInfo<T> type)
        where T : class
    {
        var bytes = await ReadBoundedAsync(http, MaxJsonBytes);
        if (bytes is null || bytes.Length == 0)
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

    private static Task WriteJsonAsync<T>(HttpResponse response, int status, T value, JsonTypeInfo<T> type)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, type)).AsTask();
    }
}
