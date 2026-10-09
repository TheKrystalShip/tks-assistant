using Microsoft.Extensions.Logging;

using TheKrystalShip.Speech;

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

    /// <summary>Reads a 16 kHz mono 16-bit recording, primed with <paramref name="priming"/>.</summary>
    Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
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

    public Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken) =>
        Task.FromResult((SpeechProtocol.Outcome.Unavailable, string.Empty));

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

/// <summary>
/// The daemon behind its unix socket. Connecting is what starts a socket-activated daemon, so this never
/// launches a process or knows whether the models are loaded.
/// </summary>
internal sealed class DaemonSpeechBackend(string socketPath, ILogger logger) : ISpeechBackend, IDisposable
{
    private readonly SpeechClient _client = new(socketPath, logger);

    public bool Provisioned => _client.IsProvisioned;

    public void Wake() => _client.Wake();

    public async Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.TranscribeAsync(pcm16k, priming, ifIdle: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not recognise a recording");
            return (SpeechProtocol.Outcome.Failed, string.Empty);
        }
    }

    public async Task<(SpeechProtocol.Outcome Outcome, SpeechScan Scan)> ScanAsync(
        byte[] pcm16k, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ScanAsync(pcm16k, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not scan a window");
            return (SpeechProtocol.Outcome.Failed, SpeechScan.Empty);
        }
    }

    public async Task<byte[]?> SynthesizeAsync(
        string text, SpeechProtocol.Format format, string? voice, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.SynthesizeAsync(text, format, voice, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not synthesise a line");
            return null;
        }
    }

    public async Task<IReadOnlyList<string>?> VoicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (_, voices) = await _client.VoicesAsync(cancellationToken);
            return voices.Count > 0 ? voices : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not list the voices");
            return null;
        }
    }

    public async Task<SpeechStatus?> StatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _client.StatusAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not read the daemon's status");
            return null;
        }
    }

    public void Dispose() => _client.Dispose();
}
