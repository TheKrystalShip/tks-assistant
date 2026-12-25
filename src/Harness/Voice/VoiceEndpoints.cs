using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Voice;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// The person's hands-free voice session (<c>docs/harness-protocol.md</c>): open or move it, read it, keep it alive, close it,
/// and say something in it as a recording or as text. The person is the subject in the route, as in every
/// <c>/people/{subject}</c> route, and the agent is the request's.
/// </summary>
internal static class VoiceEndpoints
{
    private const string Json = "application/json";

    public static void MapVoice(this IEndpointRouteBuilder routes)
    {
        const string Tag = "voice";

        routes.MapPut("/people/{subject}/voice", OpenAsync)
            .WithName("openVoice").WithTags(Tag)
            .Accepts<VoiceOpen>(Json)
            .Produces<VoiceSession>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/voice", Read)
            .WithName("readVoice").WithTags(Tag)
            .Produces<VoiceSession>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/voice", Close)
            .WithName("closeVoice").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent);

        routes.MapPost("/people/{subject}/voice/alive", Alive)
            .WithName("keepVoiceAlive").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapPost("/people/{subject}/voice/utterances", HearAsync)
            .WithName("hearVoice").WithTags(Tag)
            // Any type reaches the handler, which refuses what is neither a recording nor JSON as a bad request.
            .Accepts<VoiceUtterance>("*/*", Json, "audio/L16")
            .Produces<VoiceOutcome>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status502BadGateway)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> OpenAsync(string subject, HttpContext http, [FromServices] VoiceDesk desk)
    {
        var body = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.VoiceOpen);
        if (body is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a voice session to open.");

        var opened = await desk.OpenAsync(AgentScope.AgentOf(http), subject, body, http.RequestAborted);
        return opened.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, refusal.Error, refusal.Message, refusal.Problems)
            : Results.Json(opened.Value!, AgentContractsJsonContext.Default.VoiceSession);
    }

    private static IResult Read(string subject, HttpContext http, [FromServices] VoiceDesk desk) =>
        desk.Get(AgentScope.AgentOf(http), subject) is { } session
            ? Results.Json(session, AgentContractsJsonContext.Default.VoiceSession)
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.VoiceClosed);

    private static IResult Close(string subject, HttpContext http, [FromServices] VoiceDesk desk)
    {
        desk.Close(AgentScope.AgentOf(http), subject);
        return Results.NoContent();
    }

    private static IResult Alive(string subject, HttpContext http, [FromServices] VoiceDesk desk) =>
        desk.Alive(AgentScope.AgentOf(http), subject)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.VoiceClosed);

    private static async Task<IResult> HearAsync(
        string subject, HttpContext http, [FromServices] VoiceDesk desk, [FromServices] SpeechService speech,
        [FromHeader(Name = HarnessRoutes.SpeechVocabularyHeader)] string? vocabulary,
        [FromHeader(Name = HarnessRoutes.VoiceContinuesHeader)] string? continues,
        [FromHeader(Name = HarnessRoutes.VoiceMutedHeader)] string? muted)
    {
        var plugin = AgentScope.AgentOf(http);
        // A session that is not open answers before any audio is read or transcribed.
        if (!desk.Alive(plugin, subject))
            return HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.VoiceClosed);

        var type = http.Request.ContentType ?? "";
        Answer<VoiceOutcome> outcome;
        if (type.StartsWith("audio/l16", StringComparison.OrdinalIgnoreCase))
        {
            if (RateOf(type) is { } rate && rate != 16000)
                return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "A recording is 16 kHz: audio/L16; rate=16000.");
            if (!speech.Available)
                return SpeechEndpoints.Unavailable("This host has no speech engine, so it cannot hear a recording. Send text instead.");
            if (!SpeechVocabularyHeader.TryDecode(vocabulary, out var live))
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                    $"{HarnessRoutes.SpeechVocabularyHeader} must be the base64url of a UTF-8 JSON array of strings.");

            // A value that is not understood is refused, so nothing said by a person who is muted is taken as said to the assistant.
            if (!string.IsNullOrEmpty(muted) && muted != "1")
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, $"{HarnessRoutes.VoiceMutedHeader} is 1 or absent.");

            var pcm = await SpeechEndpoints.ReadAudioAsync(http, SpeechLimits.MaxTranscribeBytes);
            if (pcm is { Length: 0 })
                return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "No audio was sent.");
            if (pcm is null)
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                    $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.");
            if (pcm.Length % 2 != 0)
                return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The audio is not 16-bit samples.");

            outcome = await desk.HearRecordingAsync(
                plugin, subject, pcm, [.. live], string.IsNullOrWhiteSpace(continues) ? null : continues, muted == "1", http.RequestAborted);
        }
        else if (type.StartsWith(Json, StringComparison.OrdinalIgnoreCase))
        {
            var meta = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.VoiceUtterance);
            if (meta is null || (meta.Text is null && meta.Continues is null && meta.Unheard != true && meta.Muted != true))
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                    "The body is neither a recording, an utterance with text, an unheard one nor a settle.");
            outcome = await desk.HearAsync(plugin, subject, meta, http.RequestAborted);
        }
        else
        {
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"An utterance is a recording ({HarnessRoutes.VoiceAudioType}) or JSON with text.");
        }

        return outcome.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(outcome.Value!, AgentContractsJsonContext.Default.VoiceOutcome);
    }

    // The rate parameter of an audio/L16 type; null when it names none.
    private static int? RateOf(string type)
    {
        foreach (var part in type.Split(';', StringSplitOptions.TrimEntries).Skip(1))
            if (part.StartsWith("rate=", StringComparison.OrdinalIgnoreCase) && int.TryParse(part[5..], out var rate))
                return rate;
        return null;
    }
}

/// <summary>Ends the voice sessions whose client stopped calling, so a closed page's session does not stay open.</summary>
internal sealed class VoiceSweep(VoiceDesk desk, Microsoft.Extensions.Options.IOptions<HarnessOptions> options) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.VoiceGone <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            desk.Sweep();
    }
}
