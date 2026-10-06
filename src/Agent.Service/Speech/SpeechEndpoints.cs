using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace TheKrystalShip.Agent.Service.Speech;

/// <summary>The routes <see cref="SpeechEndpoints.MapAssistantSpeech"/> mapped.</summary>
public sealed record AssistantSpeechEndpoints(RouteHandlerBuilder Speech, RouteHandlerBuilder Transcribe);

/// <summary>Whether this assistant hears and speaks, and hearing one recording.</summary>
public static class SpeechEndpoints
{
    /// <summary>Three minutes of 16kHz mono 16-bit audio, the ceiling a recording is refused above.</summary>
    public const int MaxUtteranceBytes = 3 * 60 * 16000 * 2;

    public static AssistantSpeechEndpoints MapAssistantSpeech(this IEndpointRouteBuilder routes)
    {
        // Asked before a surface offers a microphone or a Read-aloud toggle. A question about this assistant,
        // not the caller, and cheap: it starts nothing and loads nothing.
        var speech = routes.MapGet("/speech", (
            HttpContext http, IAssistantCallers callers, ISpokenReplies replies, ISpokenWords words) =>
            callers.Caller(http) is null
                ? Results.Unauthorized()
                : Results.Ok(new SpeechResponse(words.Available, replies.Available)));

        // One utterance in, the words in it out: 16kHz mono signed 16-bit PCM, whisper's native input, which
        // the browser has already resampled to. Raw rather than a container: the sample rate is the contract.
        //
        // The transcript is returned, never sent. What somebody says into a microphone is a draft until they
        // look at it — recognition is wrong often enough that turning a voice note straight into a turn would
        // ask the assistant things nobody said.
        var transcribe = routes.MapPost("/transcribe", async (
            HttpContext http, IAssistantCallers callers, ISpokenWords words, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            if (!words.Available)
                return Results.Json(
                    new { error = "This host has no speech engine, so it cannot transcribe anything." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            // Read with a hard ceiling rather than trusting Content-Length, which is a claim: long enough for
            // anything dictated at a chat box, short enough that one note cannot hold the recogniser — a single
            // pass at a time — against everyone else.
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, ct);
            byte[] pcm = buffer.ToArray();

            if (pcm.Length == 0)
                return Results.BadRequest(new { error = "No audio was sent." });
            if (pcm.Length > MaxUtteranceBytes)
                return Results.BadRequest(new { error = "That recording is too long — keep it under three minutes." });
            // A 16-bit sample is two bytes, so an odd length is not the documented format. It would still
            // transcribe, off by half a sample for the whole run, which is worse than refusing.
            if (pcm.Length % 2 != 0)
                return Results.BadRequest(new { error = "The audio is not 16-bit samples." });

            string? heard = await words.HearAsync(caller, pcm, ct);

            // Null is the pass not happening; empty is a pass that ran and found nothing. Told apart, because
            // "we could not listen" and "you did not say anything" send somebody to different places.
            if (heard is null)
                return Results.Json(
                    new { error = "The speech engine could not read that recording." },
                    statusCode: StatusCodes.Status502BadGateway);

            return Results.Ok(new TranscriptResponse(heard));
        });

        return new AssistantSpeechEndpoints(speech, transcribe);
    }
}
