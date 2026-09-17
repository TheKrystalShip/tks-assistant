
namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// Turns captured speech into words.
/// </summary>
/// <remarks>
/// The seam between hearing and understanding. Capture knows nothing about how recognition is done
/// and recognition knows nothing about Discord, which is what lets the recogniser be swapped, moved
/// off this machine, or be missing entirely without the voice connection changing.
/// </remarks>
public interface ISpeechToText
{
    /// <summary>Whether a recogniser is actually available to ask.</summary>
    /// <remarks>
    /// A model file that is not on disk is the ordinary case on a host that has not been set up for
    /// voice, and it is a fact worth reporting once at startup rather than discovering per utterance.
    /// </remarks>
    bool IsAvailable { get; }

    /// <summary>
    /// Transcribes 16 kHz mono signed 16-bit PCM.
    /// </summary>
    /// <remarks>
    /// Returns null when nothing was recognised, which is a normal outcome — a door closing and a
    /// cough both reach here as audio, and neither is words. Empty text and null mean the same thing
    /// to a caller and the implementation is free to return either.
    /// </remarks>
    Task<string?> TranscribeAsync(VoiceUtterance utterance, CancellationToken ct = default);

    /// <summary>
    /// Transcribes only if the recogniser is free this instant, and gives up rather than queueing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For work that is worth doing and never worth waiting for. A recogniser can only run one pass
    /// at a time, so anything speculative that queued would sit in front of somebody's finished
    /// sentence — spending the wait it was added to shorten.
    /// </para>
    /// <para>
    /// <b>Busy is its own answer.</b> Nothing recognised and nothing attempted call for different
    /// things: a clip that was read and held no trigger is done with, while a clip the recogniser was
    /// too occupied to read is still unread, and the same sentence offered again a moment later is
    /// worth trying.
    /// </para>
    /// </remarks>
    Task<IdleReading> TranscribeIfIdleAsync(VoiceUtterance utterance, CancellationToken ct = default);
}

/// <summary>
/// What a recogniser made of a clip it was asked to read only if it was free.
/// </summary>
/// <param name="Read">False when the recogniser was busy and the clip was never looked at.</param>
/// <param name="Transcript">What was recognised; null when nothing was, or nothing was read.</param>
public readonly record struct IdleReading(bool Read, string? Transcript)
{
    /// <summary>The recogniser was occupied, so the clip is still unread.</summary>
    public static IdleReading Busy => default;

    /// <summary>The clip was read, and this is what it held.</summary>
    public static IdleReading Of(string? transcript) => new(true, transcript);
}

/// <summary>
/// Something somebody asked the bot to do, out loud.
/// </summary>
/// <param name="SpeakerId">The Discord account that said it.</param>
/// <param name="SpeakerName">That account's display name.</param>
/// <param name="GuildId">The Discord server it was said in.</param>
/// <param name="ChannelId">The voice channel it was said in.</param>
/// <param name="Text">
/// What was asked, with the trigger removed. Empty when somebody said the trigger and nothing else.
/// </param>
/// <param name="Transcript">The whole thing as recognised, trigger included, for the log.</param>
/// <param name="Spoken">How long the audio ran — the floor under any latency measured from it.</param>
/// <param name="EndedAt">
/// When the speaker stopped talking. What a person waits from is this moment, not the moment the
/// utterance was closed a silence gap later nor the moment recognition finished, so it is the only
/// honest zero for measuring how long a request took to act on. Null for a command not built from
/// captured audio.
/// </param>
public sealed record VoiceCommand(
    ulong SpeakerId,
    string SpeakerName,
    ulong GuildId,
    ulong ChannelId,
    string Text,
    string Transcript,
    TimeSpan Spoken,
    VoiceWaiting? Answering = null,
    bool Triggered = true,
    DateTimeOffset? EndedAt = null);

/// <summary>
/// What to do about something the bot was asked out loud.
/// </summary>
/// <remarks>
/// Separate from the sink that produced it: recognising that somebody addressed the bot and deciding
/// what that means are different jobs, and only the second one needs to know the assistant exists.
/// </remarks>
public interface IVoiceCommandHandler
{
    /// <summary>Handles one spoken command. Must not throw.</summary>
    ValueTask HandleAsync(VoiceCommand command, CancellationToken ct = default);
}
