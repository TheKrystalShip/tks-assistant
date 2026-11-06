using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Attachments;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness;

/// <summary>
/// The harness's routes (<c>docs/harness-protocol.md</c>). Authentication has already named the plugin
/// behind every request except <c>/health</c>; each route acts only for that plugin.
/// </summary>
internal static class HarnessEndpoints
{
    public static void MapHarness(this IEndpointRouteBuilder routes)
    {
        const string Json = "application/json";
        const string EventStream = "text/event-stream";

        routes.MapGet(HarnessRoutes.Health, () => Results.Text("ok"))
            .WithName("health").WithTags("service")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");

        routes.MapPut("/profiles/{plugin}", PutProfileAsync)
            .WithName("registerProfile").WithTags("profiles")
            .Accepts<PluginProfile>(Json)
            .Produces<ProfileRegistered>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status403Forbidden);

        routes.MapPost(HarnessRoutes.Turns, PostTurnAsync)
            .WithName("openTurn").WithTags("turns")
            .Accepts<TurnRequest>(Json)
            .Produces<string>(StatusCodes.Status200OK, EventStream)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapGet("/turns/{turnId}/events", GetEventsAsync)
            .WithName("turnEvents").WithTags("turns")
            .Produces<string>(StatusCodes.Status200OK, EventStream)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/turns/{turnId}", DeleteTurn)
            .WithName("cancelTurn").WithTags("turns")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/turns/{turnId}/tools/{callId}", PostToolResultAsync)
            .WithName("answerToolCall").WithTags("tool calls")
            .Accepts<ToolResultPost>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapPost("/turns/{turnId}/tools/{callId}/progress", PostToolProgressAsync)
            .WithName("reportToolProgress").WithTags("tool calls")
            .Accepts<ToolProgressPost>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapGet("/turns/{turnId}/pending", GetPending)
            .WithName("pendingToolCalls").WithTags("tool calls")
            .Produces<PendingToolCalls>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost(HarnessRoutes.Complete, PostCompleteAsync)
            .WithName("complete").WithTags("completion")
            .Accepts<CompleteRequest>(Json)
            .Produces<CompleteResponse>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapConversations();
        routes.MapPersonTurns();
        routes.MapReview();
        routes.MapMemory();
        routes.MapCommands();
        routes.MapStatus();
        routes.MapSpeech();
        routes.MapAttachments();
        routes.MapImages();
    }

    // ---- profiles -----------------------------------------------------------------------------

    private static async Task<IResult> PutProfileAsync(
        string plugin,
        HttpContext http,
        [FromServices] ProfileRegistry registry,
        [FromServices] ProfileWarmer warmer,
        [FromServices] SpeechService speech,
        [FromServices] EndpointDataSource endpoints,
        [FromServices] ILogger<ProfileRegistry> logger)
    {
        if (!string.Equals(plugin, PluginAuthentication.PluginOf(http), StringComparison.Ordinal))
            return Refusal(StatusCodes.Status403Forbidden, HarnessErrors.Forbidden);

        var profile = await ReadAsync(http, AgentContractsJsonContext.Default.PluginProfile);
        if (profile is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a profile.");

        Registration registration;
        try
        {
            registration = registry.Register(plugin, profile, await speech.ProblemsAsync(profile, http.RequestAborted));
        }
        catch (AssistantTextUnavailableException ex)
        {
            logger.LogError(ex, "Registering the profile of {Plugin} failed: the base prompt is missing", plugin);
            return Refusal(StatusCodes.Status500InternalServerError, HarnessErrors.PromptUnavailable, ex.Message);
        }

        if (registration.Problems.Count > 0)
            return Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.ProfileInvalid, problems: registration.Problems);

        if (registration.Added)
        {
            logger.LogInformation("Registered the profile of {Plugin} as {Hash}", plugin, registration.Profile!.Hash);
            warmer.Warm(registration.Profile);
        }

        return Results.Json(
            new ProfileRegistered { Hash = registration.Profile!.Hash, PersonRoutes = PersonRoutes.Of(endpoints) },
            AgentContractsJsonContext.Default.ProfileRegistered);
    }

    // ---- turns --------------------------------------------------------------------------------

    private static async Task<IResult> PostTurnAsync(
        HttpContext http,
        [FromServices] ProfileRegistry registry,
        [FromServices] TurnManager turns,
        [FromServices] IAttachmentStore attachments,
        [FromServices] IConversationStore conversations,
        [FromServices] ILlmImageInput images,
        [FromServices] TokenCalibration calibration,
        [FromServices] IOptions<HarnessOptions> options)
    {
        var plugin = PluginAuthentication.PluginOf(http);
        var request = await ReadAsync(http, AgentContractsJsonContext.Default.TurnRequest);
        if (request is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a turn request.");

        var problems = Problems(request);
        if (problems.Count > 0)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, problems: problems);

        // A message id already opened is answered from its log, whatever has become of its profile.
        var turn = turns.FindByMessage(plugin, request.MessageId);
        if (turn is null)
        {
            if (registry.Find(plugin, request.ProfileHash) is not { } profile)
                return Refusal(StatusCodes.Status409Conflict, HarnessErrors.ProfileUnknown);

            var (attached, refusal) = await AttachmentAdmission.ClaimAsync(
                plugin, request, attachments, conversations, images, calibration, options.Value.Attachments, http.RequestAborted);
            if (refusal is not null)
                return refusal;

            var admission = turns.Admit(plugin, request, profile, attached);
            if (admission.QueueFull)
                return Refusal(StatusCodes.Status409Conflict, HarnessErrors.QueueFull);
            turn = admission.Turn!;
        }

        await TurnStream.WriteAsync(http, turn, after: 0, options.Value.Heartbeat);
        return Results.Empty;
    }

    private static List<string> Problems(TurnRequest request)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(request.MessageId) || request.MessageId.Length > 200)
            problems.Add("messageId is required and at most 200 characters");
        if (string.IsNullOrWhiteSpace(request.ProfileHash))
            problems.Add("profileHash is required");
        if (string.IsNullOrWhiteSpace(request.ConversationId) || request.ConversationId.Length > 200)
            problems.Add("conversationId is required and at most 200 characters");
        else if (request.ConversationId.Contains('/'))
            problems.Add("conversationId may not contain '/', because the conversation routes carry it in the path");
        if (string.IsNullOrWhiteSpace(request.Person?.Subject))
            problems.Add("person.subject is required");
        else if (request.Person.Subject.Contains('/'))
            problems.Add("person.subject may not contain '/', because the person routes carry it in the path");
        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Answers is not { Count: > 0 }
            && request.Attachments is not { Count: > 0 })
            problems.Add("prompt is required unless answers or attachments are given");
        problems.AddRange(AnswerText.Problems(request.Answers));
        if (request.Speak && !SpeechFormats.IsKnown(request.SpeechFormat))
            problems.Add($"speechFormat must be {SpeechFormats.Wav} or {SpeechFormats.Pcm}");
        return problems;
    }

    private static async Task<IResult> GetEventsAsync(
        string turnId,
        HttpContext http,
        [FromServices] TurnManager turns,
        [FromServices] IOptions<HarnessOptions> options)
    {
        if (turns.Find(PluginAuthentication.PluginOf(http), turnId) is not { } turn)
            return Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        // `after` names the last frame the reader has; a browser's EventSource sends the same thing as Last-Event-ID.
        var named = http.Request.Query["after"].ToString();
        if (named.Length == 0)
            named = http.Request.Headers["Last-Event-ID"].ToString();
        var after = long.TryParse(named, out var parsed) && parsed > 0 ? parsed : 0;

        await TurnStream.WriteAsync(http, turn, after, options.Value.Heartbeat);
        return Results.Empty;
    }

    private static IResult DeleteTurn(string turnId, HttpContext http, [FromServices] TurnManager turns) =>
        turns.Cancel(PluginAuthentication.PluginOf(http), turnId)
            ? Results.NoContent()
            : Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

    // ---- tool calls ---------------------------------------------------------------------------

    private static async Task<IResult> PostToolResultAsync(
        string turnId, string callId, HttpContext http, [FromServices] TurnManager turns)
    {
        if (turns.Find(PluginAuthentication.PluginOf(http), turnId) is not { } turn)
            return Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        var post = await ReadAsync(http, AgentContractsJsonContext.Default.ToolResultPost);
        if (post is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a tool result.");

        if (PendingProblems(turn, callId, post) is { Count: > 0 } problems)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, problems: problems);

        return OutcomeOf(turn.Answer(callId, post));
    }

    // A proposal is the answer of a staged tool and a change the answer of a reversible one; an answer
    // that failed holds neither.
    private static List<string>? PendingProblems(HarnessTurn turn, string callId, ToolResultPost post)
    {
        if (post.Pending is not { } pending)
            return null;

        var problems = new List<string>();
        if (post.IsError)
            problems.Add("pending: a result that failed proposes nothing");
        if (pending.Kind is { } kind && kind != ConfirmationKinds.Proposal && !ConfirmationKinds.IsKeepable(kind))
            problems.Add($"pending.kind is '{ConfirmationKinds.Proposal}', '{ConfirmationKinds.Change}' or '{ConfirmationKinds.Edit}'");
        var wanted = pending.IsChange ? ToolClasses.Reversible : ToolClasses.Staged;
        if (turn.ToolOf(callId) is { } tool
            && turn.Profile.Profile.Tools.FirstOrDefault(t => t.Name == tool)?.Class != wanted)
            problems.Add(pending.IsChange
                ? $"pending: only a reversible tool makes a change or an edit, and {tool} is not one"
                : $"pending: only a staged tool proposes an action, and {tool} is not one");
        if (string.IsNullOrWhiteSpace(pending.Handle) || pending.Handle.Length > 200)
            problems.Add("pending.handle is required and at most 200 characters");
        if (string.IsNullOrWhiteSpace(pending.Verb))
            problems.Add("pending.verb is required");
        if (string.IsNullOrWhiteSpace(pending.Subject))
            problems.Add("pending.subject is required");
        if (pending.Edits is { Count: > 0 } edits)
        {
            if (!pending.IsChange)
                problems.Add("pending.edits: only a change or an edit carries edits");
            foreach (var edit in edits)
            {
                if (string.IsNullOrWhiteSpace(edit.Path) || edit.Path.Length > 512)
                    problems.Add("pending.edits[].path is required and at most 512 characters");
                if ((edit.Before?.Length ?? 0) > Agent.Contracts.ChangeEdit.MaxText || (edit.After?.Length ?? 0) > Agent.Contracts.ChangeEdit.MaxText)
                    problems.Add($"pending.edits[].before and .after are at most {Agent.Contracts.ChangeEdit.MaxText} characters");
                if (edit.StartLine is < 1)
                    problems.Add("pending.edits[].startLine is at least 1");
            }
        }
        return problems;
    }

    private static async Task<IResult> PostToolProgressAsync(
        string turnId, string callId, HttpContext http, [FromServices] TurnManager turns)
    {
        if (turns.Find(PluginAuthentication.PluginOf(http), turnId) is not { } turn)
            return Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        var post = await ReadAsync(http, AgentContractsJsonContext.Default.ToolProgressPost);
        if (post is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a progress report.");

        return OutcomeOf(turn.Progress(callId, post.Text));
    }

    private static IResult OutcomeOf(CallOutcome outcome) => outcome switch
    {
        CallOutcome.Accepted => Results.NoContent(),
        CallOutcome.Unknown => Refusal(StatusCodes.Status404NotFound, HarnessErrors.CallUnknown),
        _ => Refusal(StatusCodes.Status409Conflict, HarnessErrors.CallClosed),
    };

    private static IResult GetPending(string turnId, HttpContext http, [FromServices] TurnManager turns) =>
        turns.Find(PluginAuthentication.PluginOf(http), turnId) is { } turn
            ? Results.Json(turn.Pending(), AgentContractsJsonContext.Default.PendingToolCalls)
            : Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

    // ---- completion ---------------------------------------------------------------------------

    private static async Task<IResult> PostCompleteAsync(
        HttpContext http,
        [FromServices] ProfileRegistry registry,
        [FromServices] IBackendScheduler scheduler)
    {
        var request = await ReadAsync(http, AgentContractsJsonContext.Default.CompleteRequest);
        if (request is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a completion request.");

        var messages = new List<LlmMessage>();
        var problems = new List<string>();
        foreach (var message in request.Messages ?? [])
        {
            switch (message.Role)
            {
                case "system": messages.Add(LlmMessage.System(message.Content ?? "")); break;
                case "user": messages.Add(LlmMessage.User(message.Content ?? "")); break;
                case "assistant": messages.Add(LlmMessage.Assistant(message.Content ?? "")); break;
                default: problems.Add($"messages: the role '{message.Role}' must be system, user or assistant"); break;
            }
        }

        if (messages.Count == 0 && problems.Count == 0)
            problems.Add("messages: at least one message is required");
        if (problems.Count > 0)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, problems: problems);

        if (registry.Find(PluginAuthentication.PluginOf(http), request.ProfileHash ?? "") is not { } profile)
            return Refusal(StatusCodes.Status409Conflict, HarnessErrors.ProfileUnknown);

        var result = await scheduler.ChatAsync(
            profile.Family,
            messages,
            tools: null,
            new LlmRequestOptions { MaxTokens = request.MaxTokens, Temperature = request.Temperature },
            http.RequestAborted);
        if (result.IsFailure)
            return Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.BackendUnavailable, result.Error);

        return Results.Json(
            new CompleteResponse
            {
                Text = result.Value!.Content ?? "",
                Usage = TurnManager.UsageOf(result.Value.Usage),
            },
            AgentContractsJsonContext.Default.CompleteResponse);
    }

    // ---- shared -------------------------------------------------------------------------------

    internal static async Task<T?> ReadAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(http.Request.Body, typeInfo, http.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A body that may be absent: an empty body reads as a default <typeparamref name="T"/>, a body that
    /// is not JSON of its shape as null.
    /// </summary>
    internal static async Task<T?> ReadOptionalAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo)
        where T : class, new()
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        if (buffer.Length == 0 || IsBlank(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)))
            return new T();

        try
        {
            return JsonSerializer.Deserialize(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsBlank(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            if (b is not (byte)' ' and not (byte)'\n' and not (byte)'\r' and not (byte)'\t')
                return false;
        return true;
    }

    internal static IResult Refusal(int status, string error, string? message = null, IReadOnlyList<string>? problems = null) =>
        Results.Json(
            new HarnessError { Error = error, Message = message, Problems = problems },
            AgentContractsJsonContext.Default.HarnessError,
            statusCode: status);
}
