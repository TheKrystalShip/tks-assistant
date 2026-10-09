using System.Text;

using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Speech;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A speech daemon the test drives: no socket and no models. What it was asked is kept, and what it
/// answers is set by the test. Audio is the text of the line it was asked to say, so a frame can be
/// read back to the sentence it carries.
/// </summary>
internal sealed class FakeSpeechBackend : ISpeechBackend
{
    private readonly List<(string Text, SpeechProtocol.Format Format, string? Voice)> _said = [];
    private readonly List<(byte[] Pcm, string Priming)> _heard = [];
    private readonly List<byte[]> _scanned = [];

    public bool Provisioned { get; set; } = true;

    public int Wakes { get; set; }

    public int StatusReads { get; set; }

    public int VoiceReads { get; set; }

    /// <summary>What the daemon reports about itself; null is a daemon that would not answer.</summary>
    public SpeechStatus? Status { get; set; } = Ready();

    /// <summary>The installed voices; null is a list that could not be read.</summary>
    public IReadOnlyList<string>? Voices { get; set; } = ["af_sky", "am_adam"];

    public Func<string, byte[]?>? Audio { get; set; }

    /// <summary>Awaited before every line is synthesised, so a test can hold the daemon.</summary>
    public Func<string, Task>? BeforeSaying { get; set; }

    public (SpeechProtocol.Outcome Outcome, string Text) Hearing { get; set; } = (SpeechProtocol.Outcome.Done, "");

    public (SpeechProtocol.Outcome Outcome, SpeechScan Scan) Scanning { get; set; } = (SpeechProtocol.Outcome.Done, SpeechScan.Empty);

    public IReadOnlyList<(string Text, SpeechProtocol.Format Format, string? Voice)> Said
    {
        get { lock (_said) return [.. _said]; }
    }

    public IReadOnlyList<(byte[] Pcm, string Priming)> Heard
    {
        get { lock (_heard) return [.. _heard]; }
    }

    public IReadOnlyList<byte[]> Scanned
    {
        get { lock (_scanned) return [.. _scanned]; }
    }

    /// <summary>The audio <see cref="SynthesizeAsync"/> returns for a line, read back as text.</summary>
    public static string Spoken(byte[] audio) => Encoding.UTF8.GetString(audio);

    /// <summary>A daemon at rest: models not loaded, every lane's model file present.</summary>
    public static SpeechStatus Ready(bool loaded = false) => new()
    {
        StartedAt = new DateTimeOffset(2026, 10, 9, 14, 0, 0, TimeSpan.Zero),
        Loaded = loaded,
        LoadedAt = loaded ? new DateTimeOffset(2026, 10, 9, 14, 1, 0, TimeSpan.Zero) : null,
        SpeakingVoice = "af_sky",
        Hearing = Lane(loaded),
        Scanning = Lane(loaded),
        Speaking = Lane(loaded),
    };

    /// <summary>A lane that has nothing to load: no model file, so it can do nothing.</summary>
    public static SpeechLane NoModel() => new() { Available = false, ModelBytes = 0, Detail = "no model" };

    private static SpeechLane Lane(bool loaded) => new() { Available = loaded, ModelBytes = 1000, Detail = loaded ? "ready" : "not loaded yet" };

    public void Wake() => Wakes++;

    public Task<(SpeechProtocol.Outcome Outcome, string Text)> TranscribeAsync(
        byte[] pcm16k, string priming, CancellationToken cancellationToken)
    {
        lock (_heard)
            _heard.Add((pcm16k, priming));
        return Task.FromResult(Hearing);
    }

    public Task<(SpeechProtocol.Outcome Outcome, SpeechScan Scan)> ScanAsync(byte[] pcm16k, CancellationToken cancellationToken)
    {
        lock (_scanned)
            _scanned.Add(pcm16k);
        return Task.FromResult(Scanning);
    }

    public async Task<byte[]?> SynthesizeAsync(
        string text, SpeechProtocol.Format format, string? voice, CancellationToken cancellationToken)
    {
        if (BeforeSaying is { } before)
            await before(text);

        lock (_said)
            _said.Add((text, format, voice));
        return Audio is { } audio ? audio(text) : Encoding.UTF8.GetBytes(text);
    }

    public Task<IReadOnlyList<string>?> VoicesAsync(CancellationToken cancellationToken)
    {
        VoiceReads++;
        return Task.FromResult(Voices);
    }

    public Task<SpeechStatus?> StatusAsync(CancellationToken cancellationToken)
    {
        StatusReads++;
        return Task.FromResult(Status);
    }
}
