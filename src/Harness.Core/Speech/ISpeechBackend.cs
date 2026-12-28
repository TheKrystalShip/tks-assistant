using Microsoft.Extensions.Logging;

using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Speech;

/// <summary>
/// The speech daemon as the harness uses it. Every member answers with an absence, never an exception,
/// when there is no daemon, no model or no card: a host without speech is the ordinary case.
/// </summary>
internal interface ISpeechBackend
{
    /// <summary>Whether the daemon's socket exists. Answered without starting or loading anything.</summary>
    bool Provisioned { get; }

    /// <summary>Asks the daemon to load its models without waiting for it.</summary>
    void Wake();

    /// <summary>
    /// Asks the daemon to get ready to speak without waiting for it, which leaves the recogniser and the card alone where
    /// the voice runs on the processor.
    /// </summary>
    void WakeToSpeak();

    /// <summary>
    /// Reads a 16 kHz mono 16-bit recording, primed with <paramref name="priming"/>. With <paramref name="ifIdle"/> it is busy at once when
    /// the recogniser is, and never waits in front of another recording.
    /// </summary>
    Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, bool ifIdle, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a recording as <see cref="TranscribeAsync"/> does and asks whether it is a finished turn: the probability, 0 to 1,
    /// that the speaker has finished; null when the daemon gave none.
    /// </summary>
    Task<(SpeechProtocol.Outcome Outcome, string Text, double? EndOfTurn)> TranscribeJudgedAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken);

    /// <summary>Looks through a short window for what was said and when. Never waits for the recogniser.</summary>
    Task<(SpeechProtocol.Outcome Outcome, SpeechScan Scan)> ScanAsync(byte[] pcm16k, CancellationToken cancellationToken);

    /// <summary>Says <paramref name="text"/>; null when it could not be said.</summary>
    Task<byte[]?> SynthesizeAsync(
        string text, SpeechProtocol.Format format, string? voice, CancellationToken cancellationToken);

    /// <summary>The installed voices, best first; null when the list could not be read.</summary>
    Task<IReadOnlyList<string>?> VoicesAsync(CancellationToken cancellationToken);

    /// <summary>What the daemon reports about itself, which does not count as using it; null when it could not be read.</summary>
    Task<SpeechStatus?> StatusAsync(CancellationToken cancellationToken);
}

/// <summary>The backend of a harness with speech turned off.</summary>
internal sealed class NoSpeechBackend : ISpeechBackend
{
    public bool Provisioned => false;

    public void Wake()
    {
    }

    public void WakeToSpeak()
    {
    }

    public Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, bool ifIdle, CancellationToken cancellationToken) =>
        Task.FromResult((SpeechProtocol.Outcome.Unavailable, string.Empty));

    public Task<(SpeechProtocol.Outcome Outcome, string Text, double? EndOfTurn)> TranscribeJudgedAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken) =>
        Task.FromResult<(SpeechProtocol.Outcome, string, double?)>((SpeechProtocol.Outcome.Unavailable, string.Empty, null));

    public Task<(SpeechProtocol.Outcome Outcome, SpeechScan Scan)> ScanAsync(
        byte[] pcm16k, CancellationToken cancellationToken) =>
        Task.FromResult((SpeechProtocol.Outcome.Unavailable, SpeechScan.Empty));

    public Task<byte[]?> SynthesizeAsync(
        string text, SpeechProtocol.Format format, string? voice, CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);

    public Task<IReadOnlyList<string>?> VoicesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    public Task<SpeechStatus?> StatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult<SpeechStatus?>(null);
}
