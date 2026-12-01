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
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Sync;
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

        routes.MapGet(HarnessRoutes.Work, GetWorkAsync)
            .WithName("work").WithTags("turns")
            .Produces<PluginWork>();

        routes.MapPost(HarnessRoutes.Work + "/{inputId}/check", PostWorkCheckAsync)
            .WithName("checkWork").WithTags("turns")
            .Accepts<WorkCheckPost>(Json)
            .Produces<WorkCheckAnswer>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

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
        routes.MapPerson();
        routes.MapSync();
        routes.MapCommands();
        routes.MapStatus();
        routes.MapSpeech();
        routes.MapAttachments();
        routes.MapImages();
        routes.MapPermissions();
    }

    // ---- profiles -----------------------------------------------------------------------------

    private static async Task<IResult> PutProfileAsync(
        string plugin,
        HttpContext http,
        [FromServices] LocalHarness harness,
        [FromServices] EndpointDataSource endpoints)
    {
        if (!string.Equals(plugin, PluginAuthentication.PluginOf(http), StringComparison.Ordinal))
            return Refusal(StatusCodes.Status403Forbidden, HarnessErrors.Forbidden);

        var profile = await ReadAsync(http, AgentContractsJsonContext.Default.PluginProfile);
        if (profile is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a profile.");

        var registered = await harness.RegisterProfileAsync(plugin, profile, http.RequestAborted);
        return registered.Refusal is { } refusal
            ? Refusal(refusal)
            : Results.Json(
                new ProfileRegistered { Hash = registered.Value!, PersonRoutes = PersonRoutes.Of(endpoints) },
                AgentContractsJsonContext.Default.ProfileRegistered);
    }

    // ---- turns --------------------------------------------------------------------------------

    private static async Task<IResult> PostTurnAsync(
        HttpContext http,
        [FromServices] LocalHarness harness,
        [FromServices] IOptions<HarnessOptions> options)
    {
        var request = await ReadAsync(http, AgentContractsJsonContext.Default.TurnRequest);
        if (request is null)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a turn request.");

        var admitted = await harness.AdmitAsync(PluginAuthentication.PluginOf(http), request, http.RequestAborted);
        if (admitted.Refusal is { } refusal)
            return Refusal(refusal);

        // A message the conversation's inbox holds is answered with that alone; the turn that takes it is followed by its id.
        if (admitted.Value!.Held is { } held)
        {
            await TurnStream.WriteOnlyAsync(http, held);
            return Results.Empty;
        }

        // `reader=plugin` is the plugin reading the turn to run its tools; any other reader is a person's surface.
        var surface = http.Request.Query["reader"].ToString() != "plugin";
        await TurnStream.WriteAsync(http, admitted.Value!.Turn, after: 0, options.Value.Heartbeat, surface);
        return Results.Empty;
    }

    private static async Task<IResult> GetEventsAsync(
        string turnId,
        HttpContext http,
        [FromServices] LocalHarness harness,
        [FromServices] IOptions<HarnessOptions> options)
    {
        if (harness.Find(PluginAuthentication.PluginOf(http), turnId) is not { } turn)
            return Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        // `after` names the last frame the reader has; a browser's EventSource sends the same thing as Last-Event-ID.
        var named = http.Request.Query["after"].ToString();
        if (named.Length == 0)
            named = http.Request.Headers["Last-Event-ID"].ToString();
        var after = long.TryParse(named, out var parsed) && parsed > 0 ? parsed : 0;

        // `reader=plugin` is the plugin reading the turn again to run its tools; any other reader is a surface it relays.
        var surface = http.Request.Query["reader"].ToString() != "plugin";
        await TurnStream.WriteAsync(http, turn, after, options.Value.Heartbeat, surface);
        return Results.Empty;
    }

    private static async Task<IResult> GetWorkAsync(HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(await harness.WorkAsync(PluginAuthentication.PluginOf(http), http.RequestAborted), AgentContractsJsonContext.Default.PluginWork);

    private static async Task<IResult> PostWorkCheckAsync(string inputId, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await ReadAsync(http, AgentContractsJsonContext.Default.WorkCheckPost) is not { } post)
            return Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a check's result.");
        var answer = await harness.CheckWorkAsync(PluginAuthentication.PluginOf(http), inputId, post, http.RequestAborted);
        return answer.Refusal is { } refusal
            ? Refusal(refusal)
            : Results.Json(answer.Value!, AgentContractsJsonContext.Default.WorkCheckAnswer);
    }

    private static IResult DeleteTurn(string turnId, HttpContext http, [FromServices] LocalHarness harness) =>
        harness.Cancel(PluginAuthentication.PluginOf(http), turnId)
            ? Results.NoContent()
            : Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

    // ---- tool calls ---------------------------------------------------------------------------

    private static async Task<IResult> PostToolResultAsync(
        string turnId, string callId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await ReadAsync(http, AgentContractsJsonContext.Default.ToolResultPost);
        if (post is null)
            return harness.Find(PluginAuthentication.PluginOf(http), turnId) is null
                ? Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown)
                : Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a tool result.");

        return NoContentOr(harness.AnswerTool(PluginAuthentication.PluginOf(http), turnId, callId, post));
    }

    private static async Task<IResult> PostToolProgressAsync(
        string turnId, string callId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await ReadAsync(http, AgentContractsJsonContext.Default.ToolProgressPost);
        if (post is null)
            return harness.Find(PluginAuthentication.PluginOf(http), turnId) is null
                ? Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown)
                : Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a progress report.");

        return NoContentOr(harness.ReportProgress(PluginAuthentication.PluginOf(http), turnId, callId, post.Text));
    }

    private static IResult GetPending(string turnId, HttpContext http, [FromServices] LocalHarness harness) =>
        harness.Pending(PluginAuthentication.PluginOf(http), turnId) is { } pending
            ? Results.Json(pending, AgentContractsJsonContext.Default.PendingToolCalls)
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

    /// <summary>A refusal of the core's, with the status its code is answered with.</summary>
    internal static IResult Refusal(HarnessError refusal) =>
        Results.Json(refusal, AgentContractsJsonContext.Default.HarnessError, statusCode: StatusOf(refusal.Error));

    /// <summary>204 for an answer that holds nothing, or the refusal it holds.</summary>
    internal static IResult NoContentOr(HarnessError? refusal) => refusal is null ? Results.NoContent() : Refusal(refusal);

    internal static int StatusOf(string code) => code switch
    {
        HarnessErrors.Unauthorized => StatusCodes.Status401Unauthorized,
        HarnessErrors.Forbidden => StatusCodes.Status403Forbidden,
        HarnessErrors.TurnUnknown or HarnessErrors.CallUnknown or HarnessErrors.PermissionUnknown or HarnessErrors.NotFound
            => StatusCodes.Status404NotFound,
        HarnessErrors.ProfileUnknown or HarnessErrors.QueueFull or HarnessErrors.CallClosed or HarnessErrors.PermissionReplied
            or HarnessErrors.MemoryFull or HarnessErrors.NothingToResume or HarnessErrors.NothingToContinue or HarnessErrors.TurnRunning
            or HarnessErrors.ConversationElsewhere or HarnessErrors.InputUnknown => StatusCodes.Status409Conflict,
        HarnessErrors.PromptUnavailable => StatusCodes.Status500InternalServerError,
        HarnessErrors.BackendUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };

    internal static IResult Refusal(int status, string error, string? message = null, IReadOnlyList<string>? problems = null) =>
        Results.Json(
            new HarnessError { Error = error, Message = message, Problems = problems },
            AgentContractsJsonContext.Default.HarnessError,
            statusCode: status);
}
