using Microsoft.Extensions.Logging;

using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Speech;

/// <summary>
/// The daemon behind its unix socket. Connecting is what starts a socket-activated daemon, so this never
/// launches a process or knows whether the models are loaded.
/// </summary>
internal sealed class DaemonSpeechBackend(string socketPath, ILogger logger) : ISpeechBackend, IDisposable
{
    private readonly SpeechClient _client = new(socketPath, logger);

    public bool Provisioned => _client.IsProvisioned;

    public void Wake() => _client.Wake();

    public void WakeToSpeak() => _client.WakeToSpeak();

    public async Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, bool ifIdle, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.TranscribeAsync(pcm16k, priming, ifIdle, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not recognise a recording");
            return (SpeechProtocol.Outcome.Failed, string.Empty);
        }
    }

    public async Task<(SpeechProtocol.Outcome Outcome, string Text, double? EndOfTurn)> TranscribeJudgedAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.TranscribeJudgedAsync(pcm16k, priming, ifIdle: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Speech: could not recognise and judge a recording");
            return (SpeechProtocol.Outcome.Failed, string.Empty, null);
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
