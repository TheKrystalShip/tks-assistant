using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Speech for the surfaces of a plugin that live in its own process, a Discord bot for one: what the
/// harness can hear and say, without a plugin ever meeting a speech engine.
/// </summary>
/// <remarks>
/// <para>
/// <b>Speech is always an enhancement.</b> Each call answers with an absence when the harness cannot be
/// reached, has no daemon, model or card, or could not do what was asked, and never throws for it. A
/// call whose arguments cannot be sent (audio of the wrong shape) throws, because that is a bug in the
/// caller and not a property of the host.
/// </para>
/// <para>
/// <b>Three outcomes of hearing, and two of them are not failures.</b> <see cref="TranscribeAsync"/>
/// returns words; an empty string, a pass that ran and found nothing recognisable, which is what a
/// recording of a quiet room is; and null, the pass not happening. A caller that flattens the last two
/// tells somebody they said nothing when the truth is that nobody listened.
/// </para>
/// </remarks>
public sealed class PluginSpeech(
    HarnessClient harness, IEnumerable<ISpeechVocabulary> vocabulary, ILogger<PluginSpeech> logger)
{
    private readonly ISpeechVocabulary? _vocabulary = vocabulary.LastOrDefault();

    /// <summary>
    /// What the harness can hear and say now, answered without loading any model. Everything is off when the
    /// harness cannot be asked.
    /// </summary>
    public async Task<SpeechCapabilities> CapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await harness.SpeechCapabilitiesAsync(cancellationToken);
        }
        catch (HarnessException ex)
        {
            logger.LogDebug("Speech capabilities could not be read: {Error}", ex.Error);
            return new SpeechCapabilities();
        }
    }

    /// <summary>Says speech is about to be wanted (a microphone opening, a voice channel joined). Best effort.</summary>
    public async Task WakeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await harness.SpeechWakeAsync(cancellationToken);
        }
        catch (HarnessException ex)
        {
            logger.LogDebug("Speech could not be woken: {Error}", ex.Error);
        }
    }

    /// <summary>
    /// Reads a recording of <paramref name="person"/>: 16 kHz mono signed 16-bit PCM, at most
    /// <see cref="SpeechLimits.MaxTranscribeSeconds"/> seconds. The plugin's vocabulary seam adds the terms
    /// that person says.
    /// </summary>
    /// <returns>The words; an empty string when nothing recognisable was said; null when the recording was not read.</returns>
    /// <exception cref="ArgumentException">The recording is empty, too long, or not whole 16-bit samples.</exception>
    public async Task<string?> TranscribeAsync(
        PluginPerson person, byte[] pcm16k, CancellationToken cancellationToken = default)
    {
        CheckAudio(pcm16k, SpeechLimits.MaxTranscribeBytes);
        try
        {
            var header = await VocabularyHeaderAsync(person, cancellationToken);
            return (await harness.SpeechTranscribeAsync(pcm16k, header, cancellationToken)).Text;
        }
        catch (HarnessException ex)
        {
            logger.LogDebug("A recording was not read: {Error}", ex.Error);
            return null;
        }
    }

    /// <summary>
    /// Looks through a window of a voice channel, 16 kHz mono signed 16-bit PCM and at most
    /// <see cref="SpeechLimits.MaxScanSeconds"/> seconds, for what was said and when. The outcome is
    /// <see cref="SpeechOutcomes.Unavailable"/> when the harness cannot scan, and <see cref="SpeechOutcomes.Busy"/>
    /// when the recogniser was reading something else, which is the ordinary answer under load.
    /// </summary>
    /// <exception cref="ArgumentException">The window is empty, too long, or not whole 16-bit samples.</exception>
    public async Task<SpeechScanResult> ScanAsync(byte[] pcm16k, CancellationToken cancellationToken = default)
    {
        CheckAudio(pcm16k, SpeechLimits.MaxScanBytes);
        try
        {
            return await harness.SpeechScanAsync(pcm16k, cancellationToken);
        }
        catch (HarnessException ex)
        {
            logger.LogDebug("A window was not scanned: {Error}", ex.Error);
            return new SpeechScanResult { Outcome = SpeechOutcomes.Unavailable };
        }
    }

    /// <summary>
    /// Says a line in the plugin's voice, in one of <see cref="SpeechFormats"/>. Null when it could not be
    /// said.
    /// </summary>
    public async Task<byte[]?> SayAsync(
        string text, string format = SpeechFormats.Wav, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        try
        {
            return await harness.SpeechSayAsync(text, SpeechFormats.IsKnown(format) ? format : SpeechFormats.Wav, cancellationToken);
        }
        catch (HarnessException ex)
        {
            logger.LogDebug("A line was not said: {Error}", ex.Error);
            return null;
        }
    }

    /// <summary>
    /// The header that carries the terms <paramref name="person"/> says, or null when there are none. A
    /// seam that fails sends none: the recording is still worth reading.
    /// </summary>
    internal async Task<string?> VocabularyHeaderAsync(PluginPerson person, CancellationToken cancellationToken)
    {
        if (_vocabulary is null)
            return null;

        try
        {
            return SpeechVocabularyHeader.Encode(await _vocabulary.TermsAsync(person, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The speech vocabulary could not be read for a recording; sending none");
            return null;
        }
    }

    private static void CheckAudio(byte[] pcm, int max)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (pcm.Length == 0)
            throw new ArgumentException("No audio was given.", nameof(pcm));
        if (pcm.Length > max)
            throw new ArgumentException($"The audio is longer than {max / SpeechLimits.BytesPerSecond} seconds.", nameof(pcm));
        if (pcm.Length % 2 != 0)
            throw new ArgumentException("The audio is not whole 16-bit samples.", nameof(pcm));
    }
}
