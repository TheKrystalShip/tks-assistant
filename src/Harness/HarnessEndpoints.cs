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
using TheKrystalShip.Harness.Acp;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Hooks;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness;

/// <summary>
/// The harness's routes (<c>reference/assistant-harness-protocol.md</c>). <see cref="Callers.AgentScope"/> has already named
/// the agent behind every request except <c>/health</c> and the harness's own routes; each route acts only for that agent.
/// </summary>
internal static class HarnessEndpoints
{
    public static void MapHarness(this IEndpointRouteBuilder routes)
    {

        routes.MapGet(HarnessRoutes.Health, () => Results.Text("ok"))
            .WithName("health").WithTags("service")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");

        routes.MapPost(HarnessRoutes.Halt, Halt)
            .WithName("halt").WithTags("turns")
            .Produces(StatusCodes.Status204NoContent);

        routes.MapAcp();
        routes.MapConversations();
        routes.MapInbox();
        routes.MapReview();
        routes.MapMemory();
        routes.MapPastConversations();
        routes.MapKnowledge();
        routes.MapPerson();
        routes.MapCommands();
        routes.MapStatus();
        routes.MapOutside();
        routes.MapSpeech();
        routes.MapAttachments();
        routes.MapImages();
        routes.MapPermissions();
        routes.MapNotices();
        routes.MapAssistant();
        routes.MapToolSwitches();
        routes.MapHooks();
    }

    // An emergency stop for everything an agent does, whoever it does it for: a program of the machine that acts on it
    // calls this when its person pulls the plug.
    private static IResult Halt(HttpContext http, [FromServices] TurnManager turns)
    {
        turns.Halt(AgentScope.AgentOf(http));
        return Results.NoContent();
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
        HarnessErrors.Forbidden or HarnessErrors.NotLocal => StatusCodes.Status403Forbidden,
        HarnessErrors.AgentUnavailable => StatusCodes.Status503ServiceUnavailable,
        HarnessErrors.AgentUnknown => StatusCodes.Status400BadRequest,
        HarnessErrors.TurnUnknown or HarnessErrors.CallUnknown or HarnessErrors.PermissionUnknown or HarnessErrors.NotFound
            or HarnessErrors.ConfirmationUnknown => StatusCodes.Status404NotFound,
        HarnessErrors.ConfirmationForeign => StatusCodes.Status403Forbidden,
        HarnessErrors.VoiceClosed => StatusCodes.Status409Conflict,
        HarnessErrors.SpeechUnavailable => StatusCodes.Status503ServiceUnavailable,
        HarnessErrors.SpeechFailed => StatusCodes.Status502BadGateway,
        HarnessErrors.ProfileUnknown or HarnessErrors.QueueFull or HarnessErrors.CallClosed or HarnessErrors.PermissionReplied
            or HarnessErrors.NothingToResume or HarnessErrors.NothingToContinue or HarnessErrors.TurnRunning
            or HarnessErrors.ConfirmationHandled or HarnessErrors.InputUnknown or HarnessErrors.NothingToTell or HarnessErrors.ModelAway or HarnessErrors.Conflict or HarnessErrors.StorageFull
            or HarnessErrors.MemoryOff or HarnessErrors.PastConversationsOff => StatusCodes.Status409Conflict,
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
