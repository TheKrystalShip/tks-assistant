using TheKrystalShip.Speech;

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
    /// Reads a command — 16 kHz mono signed 16-bit PCM — with whatever the host primes the recogniser
    /// with, waiting for the recogniser if it is busy.
    /// </summary>
    /// <remarks>
    /// Returns null when nothing was recognised, which is a normal outcome — a door closing and a
    /// cough both reach here as audio, and neither is words. Empty text and null mean the same thing
    /// to a caller and the implementation is free to return either.
    /// </remarks>
    Task<string?> TranscribeAsync(VoiceUtterance utterance, CancellationToken ct = default);

    /// <summary>
    /// Looks through a window of somebody talking for what was said and when, without waiting for
    /// the recogniser and without priming it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Unprimed, always.</b> A recogniser told the name it is listening for hears that name in
    /// breath and hiss, and a scan runs over everything everybody says.
    /// </para>
    /// <para>
    /// <b>Busy is its own answer.</b> Nothing recognised and nothing attempted call for different
    /// things: a window that was read and held no trigger is done with, while one the recogniser was
    /// too occupied to read is offered again a moment later with more audio in it.
    /// </para>
    /// </remarks>
    Task<VoiceScan> ScanAsync(VoiceUtterance window, CancellationToken ct = default);
}

/// <summary>What a scan of one window came back with.</summary>
/// <param name="Outcome">Whether the window was read.</param>
/// <param name="Scan">The words and their times; empty unless it was read.</param>
public readonly record struct VoiceScan(VoiceScanOutcome Outcome, SpeechScan Scan)
{
    /// <summary>The recogniser was occupied, so the window is still unread.</summary>
    public static VoiceScan Busy => new(VoiceScanOutcome.Busy, SpeechScan.Empty);

    /// <summary>The recogniser could not be asked, or did not answer.</summary>
    public static VoiceScan Failed => new(VoiceScanOutcome.Failed, SpeechScan.Empty);

    /// <summary>The window was read, and this is what it held.</summary>
    public static VoiceScan Of(SpeechScan scan) => new(VoiceScanOutcome.Read, scan);
}

/// <summary>What became of a window offered for scanning.</summary>
public enum VoiceScanOutcome
{
    /// <summary>Read, and the trigger was not in it.</summary>
    Read,

    /// <summary>Not read: the recogniser was busy. The same speaker is offered again shortly.</summary>
    Busy,

    /// <summary>Not read: the recogniser failed or does not answer scans.</summary>
    Failed,

    /// <summary>Read, and the trigger was in it.</summary>
    Triggered,
}

/// <summary>
/// What scanning a window meant for its speaker.
/// </summary>
/// <param name="Outcome">Whether it was read, and whether it held the trigger.</param>
/// <param name="CaptureFrom">
/// For a trigger: how far into the window the command's audio begins — the end of the word before the
/// trigger, or the start of the window when the trigger was the first thing in it.
/// </param>
public readonly record struct VoiceScanResult(VoiceScanOutcome Outcome, TimeSpan CaptureFrom = default);

/// <summary>
/// Whether a spoken request is already whole, so it can be acted on before the speaker stops talking.
/// </summary>
/// <remarks>
/// <para>
/// <b>Optional, and a host registers one only for requests it can judge exactly.</b> People keep
/// talking after "hey MovieBot, pause" — to each other, about the film — and waiting for them to go
/// quiet leaves the film playing over the very moment somebody wanted to stop it. A host that reads a
/// closed set of verbs can say "pause" is complete the moment it is heard. A host that sends requests
/// to a language model cannot, and registers nothing: its commands end when the speaker goes quiet.
/// </para>
/// <para>
/// <b>Asked about the request, and about each leading part of it the recogniser closed with
/// punctuation</b> — "pause it" in "pause it. Did you see that?" — because people carry straight on
/// and a reading already holds the next sentence by the time it comes back. The longest part called
/// whole is acted on once two readings in a row agree on it, so a word cut off mid-syllable is not
/// taken as the request, and whatever followed it is left to the room. A clear yes or no to a staged
/// action is complete without asking.
/// </para>
/// </remarks>
public interface IVoiceCommandCompleteness
{
    /// <summary>Whether <paramref name="request"/>, with the trigger removed, is a whole request.</summary>
    bool IsComplete(string request);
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
/// capture was closed a quiet interval later nor the moment recognition finished, so it is the only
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
