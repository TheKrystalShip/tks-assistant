using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Speech;

/// <summary>
/// The speech routes (<c>docs/harness-protocol.md</c>). Each acts for the agent the request names, and
/// answers with an absence rather than a failure when the host has no daemon, model or card.
/// </summary>
internal static class SpeechEndpoints
{
    private const string Json = "application/json";
    // Raw samples whatever the caller labels them: the sample rate and width are the contract, not a media type.
    private const string Audio = "*/*";

    public static void MapSpeech(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(HarnessRoutes.Speech, CapabilitiesAsync)
            .WithName("speechCapabilities").WithTags("speech")
            .Produces<SpeechCapabilities>();

        routes.MapPost(HarnessRoutes.SpeechWake, Wake)
            .WithName("speechWake").WithTags("speech")
            .Produces(StatusCodes.Status204NoContent);

        routes.MapPost(HarnessRoutes.SpeechTranscribe, TranscribeAsync)
            .WithName("speechTranscribe").WithTags("speech")
            .Accepts<byte[]>(Audio)
            .Produces<SpeechTranscript>()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status502BadGateway)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapPost(HarnessRoutes.SpeechScan, ScanAsync)
            .WithName("speechScan").WithTags("speech")
            .Accepts<byte[]>(Audio)
            .Produces<SpeechScanResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost(HarnessRoutes.SpeechSay, SayAsync)
            .WithName("speechSay").WithTags("speech")
            .Accepts<SpeechSayRequest>(Json)
            .Produces<byte[]>(StatusCodes.Status200OK, "audio/wav", "audio/pcm")
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> CapabilitiesAsync([FromServices] SpeechService speech, CancellationToken cancellationToken) =>
        Results.Json(await speech.CapabilitiesAsync(cancellationToken), AgentContractsJsonContext.Default.SpeechCapabilities);

    private static IResult Wake([FromServices] SpeechService speech)
    {
        speech.Wake();
        return Results.NoContent();
    }

    private static async Task<IResult> TranscribeAsync(
        HttpContext http,
        [FromServices] SpeechService speech,
        [FromHeader(Name = HarnessRoutes.SpeechVocabularyHeader)] string? vocabulary,
        [FromQuery] bool ifIdle = false)
    {
        if (!speech.Available)
            return Unavailable("This host has no speech engine, so it cannot transcribe anything.");

        if (!SpeechVocabularyHeader.TryDecode(vocabulary, out var live))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"{HarnessRoutes.SpeechVocabularyHeader} must be the base64url of a UTF-8 JSON array of strings.");

        var pcm = await ReadAudioAsync(http, SpeechLimits.MaxTranscribeBytes);
        if (pcm is { Length: 0 })
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "No audio was sent.");
        if (pcm is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.");
        // A 16-bit sample is two bytes, so an odd length is not the documented format. It would still
        // transcribe, off by half a sample for the whole run, which is worse than refusing.
        if (pcm.Length % 2 != 0)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The audio is not 16-bit samples.");

        var transcription = await speech.TranscribeAsync(pcm, live, ifIdle, http.RequestAborted);

        // Three outcomes that are not the same thing: words, an empty transcript (a pass that heard
        // nothing), and a pass that did not happen. Flattening the last two tells somebody they said
        // nothing when the truth is that nobody listened.
        return transcription.Kind switch
        {
            TranscriptionKind.Heard => Results.Json(
                new SpeechTranscript { Text = transcription.Text }, AgentContractsJsonContext.Default.SpeechTranscript),
            // It was asked not to wait, and was not read: no transcript, and nothing that went wrong.
            TranscriptionKind.Busy when ifIdle => Results.NoContent(),
            TranscriptionKind.Unavailable or TranscriptionKind.Busy => Unavailable("The speech engine is not available to transcribe."),
            _ => HarnessEndpoints.Refusal(
                StatusCodes.Status502BadGateway, HarnessErrors.SpeechFailed, "The speech engine could not read that recording."),
        };
    }

    private static async Task<IResult> ScanAsync(HttpContext http, [FromServices] SpeechService speech)
    {
        // An absence is an answer: a surface scanning a voice channel asks again a moment later.
        if (!speech.Available)
            return Results.Json(
                new SpeechScanResult { Outcome = SpeechOutcomes.Unavailable }, AgentContractsJsonContext.Default.SpeechScanResult);

        var pcm = await ReadAudioAsync(http, SpeechLimits.MaxScanBytes);
        if (pcm is { Length: 0 })
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "No audio was sent.");
        if (pcm is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"A scan window is at most {SpeechLimits.MaxScanSeconds} seconds.");
        if (pcm.Length % 2 != 0)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The audio is not 16-bit samples.");

        return Results.Json(await speech.ScanAsync(pcm, http.RequestAborted), AgentContractsJsonContext.Default.SpeechScanResult);
    }

    private static async Task<IResult> SayAsync(
        HttpContext http, [FromServices] SpeechService speech)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.SpeechSayRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a line to say.");

        var text = request.Markdown ? SpokenSentences.Whole(request.Text) : request.Text;

        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            problems.Add(request.Markdown && !string.IsNullOrWhiteSpace(request.Text)
                ? "text has nothing in it to read aloud"
                : "text is required");
        else if (text.Length > SpeechLimits.MaxSayCharacters)
            problems.Add($"text is at most {SpeechLimits.MaxSayCharacters} characters");
        if (!SpeechFormats.IsKnown(request.Format))
            problems.Add($"format must be {SpeechFormats.Wav} or {SpeechFormats.Pcm}");
        if (problems.Count > 0)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, problems: problems);

        var audio = await speech.SayAsync(text, request.Format, http.RequestAborted);
        return audio is { Length: > 0 }
            ? Results.Bytes(audio, SpeechMimeTypes.Of(request.Format))
            : Unavailable("The speech engine could not say that.");
    }

    internal static IResult Unavailable(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.SpeechUnavailable, message);

    /// <summary>
    /// The body, read with a hard ceiling rather than by trusting <c>Content-Length</c>, which is a claim:
    /// long enough for anything dictated, short enough that one recording cannot hold the recogniser
    /// against everyone else. Null when the body is longer than <paramref name="max"/>.
    /// </summary>
    internal static async Task<byte[]?> ReadAudioAsync(HttpContext http, int max)
    {
        var ct = http.RequestAborted;
        var body = http.Request.Body;

        // A body of known length is read into an array of exactly that size, which is the array the
        // daemon client takes: no growing buffer and no second copy.
        if (http.Request.ContentLength is { } length)
        {
            if (length > max)
                return null;

            var exact = new byte[length];
            try
            {
                await body.ReadExactlyAsync(exact, ct);
            }
            catch (EndOfStreamException)
            {
                return [];
            }

            return exact;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
