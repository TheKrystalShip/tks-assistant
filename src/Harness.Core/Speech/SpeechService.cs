using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Speech;

/// <summary>What transcribing a recording came to.</summary>
internal enum TranscriptionKind
{
    /// <summary>The recording was read; the text is what was heard, empty when nothing recognisable was said.</summary>
    Heard,

    /// <summary>There is no daemon, model or card.</summary>
    Unavailable,

    /// <summary>The recogniser is reading something else.</summary>
    Busy,

    /// <summary>The daemon was asked and could not read the recording.</summary>
    Failed,
}

/// <summary>The result of transcribing a recording.</summary>
internal readonly record struct Transcription(TranscriptionKind Kind, string Text);

/// <summary>A recording read and judged: what was said, and the probability that the speaker has finished (null when the daemon gave none).</summary>
internal readonly record struct JudgedTranscription(Transcription Transcription, double? EndOfTurn);

/// <summary>
/// What the harness does with the speech daemon: the capabilities it reports, transcription primed with
/// a plugin's vocabulary, scanning, lines to say, and a turn read aloud. Speech is an enhancement, so
/// each of these answers with an absence when there is nothing to speak or hear with.
/// </summary>
/// <remarks>
/// <b>Reading the daemon is not using it.</b> The daemon's status does not push its idle deadline out, so
/// the capabilities and the status block are answered from it without a model being loaded; the last
/// reading is kept for <c>GET /status</c>, which never reads the daemon itself.
/// </remarks>
internal sealed class SpeechService
{
    private readonly ISpeechBackend _backend;
    private readonly SpeechOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<SpeechService> _logger;
    private readonly Lock _gate = new();

    private SpeechStatus? _read;
    private DateTimeOffset? _readAt;

    public SpeechService(
        ISpeechBackend backend, IOptions<SpeechOptions> options, TimeProvider clock, ILogger<SpeechService> logger)
    {
        _backend = backend;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Whether there is a daemon to ask: speech is on and its socket exists.</summary>
    public bool Available => _options.Enabled && _backend.Provisioned;

    /// <summary>Asks the daemon to load its models, when there is one.</summary>
    public void Wake()
    {
        if (Available)
            _backend.Wake();
    }

    // ---- capabilities and status --------------------------------------------------------------

    /// <summary>What can be done now. Every capability is off, and nothing else is claimed, when the daemon cannot be read.</summary>
    public async Task<SpeechCapabilities> CapabilitiesAsync(CancellationToken cancellationToken)
    {
        if (!Available || await ReadAsync(cancellationToken) is not { } status)
            return new SpeechCapabilities();

        return new SpeechCapabilities
        {
            Hear = Usable(status.Hearing, status.Loaded),
            Speak = Usable(status.Speaking, status.Loaded),
            Scan = Usable(status.Scanning, status.Loaded),
            Loaded = status.Loaded,
            Voice = status.SpeakingVoice.Length > 0 ? status.SpeakingVoice : null,
        };
    }

    // A lane of a daemon at rest is not loaded, which is not the same as having nothing to load: it
    // names a model file it will use, and that file being there is what makes it usable.
    private static bool Usable(SpeechLane lane, bool loaded) => lane.Available || (!loaded && lane.ModelBytes > 0);

    /// <summary>The daemon as last read. Measured fields are absent until a read has happened.</summary>
    public StatusSpeech Snapshot()
    {
        SpeechStatus? status;
        DateTimeOffset? readAt;
        lock (_gate)
            (status, readAt) = (_read, _readAt);

        var snapshot = new StatusSpeech { Enabled = _options.Enabled, Provisioned = Available };
        if (status is null)
            return snapshot;

        snapshot.ReadAt = readAt;
        snapshot.Loaded = status.Loaded;
        snapshot.LoadedAt = status.LoadedAt;
        snapshot.UnloadsAt = status.UnloadsAt;
        snapshot.Voice = status.SpeakingVoice.Length > 0 ? status.SpeakingVoice : null;
        snapshot.Hearing = Usable(status.Hearing, status.Loaded);
        snapshot.Scanning = Usable(status.Scanning, status.Loaded);
        snapshot.Speaking = Usable(status.Speaking, status.Loaded);
        return snapshot;
    }

    private async Task<SpeechStatus?> ReadAsync(CancellationToken cancellationToken)
    {
        var status = await _backend.StatusAsync(cancellationToken);
        if (status is null)
            return null;

        lock (_gate)
            (_read, _readAt) = (status, _clock.GetUtcNow());
        return status;
    }

    // ---- transcribing and scanning ------------------------------------------------------------

    /// <summary>
    /// Reads a recording. The priming text is composed from the live terms; a transcript that is only that text
    /// coming back is an empty one. With <paramref name="ifIdle"/> it does not wait for a recogniser that is reading something else: a look
    /// ahead at what is still being said must not delay what was said.
    /// </summary>
    public async Task<Transcription> TranscribeAsync(
        byte[] pcm16k, IEnumerable<string> liveTerms, bool ifIdle, CancellationToken cancellationToken)
    {
        if (!Available)
            return new Transcription(TranscriptionKind.Unavailable, "");

        var priming = SpokenVocabulary.Compose([.. liveTerms], [], []);
        var (outcome, text) = await _backend.TranscribeAsync(pcm16k, priming, ifIdle, cancellationToken);
        return Read(outcome, text, priming);
    }

    /// <summary>
    /// Reads a recording as <see cref="TranscribeAsync"/> does, and asks the daemon whether it is a finished turn. The verdict is
    /// worked out on the same audio while whisper transcribes it. It is null when the daemon gave none, which is never a verdict
    /// in either direction.
    /// </summary>
    public async Task<JudgedTranscription> TranscribeJudgedAsync(
        byte[] pcm16k, IEnumerable<string> liveTerms, CancellationToken cancellationToken)
    {
        if (!Available)
            return new JudgedTranscription(new Transcription(TranscriptionKind.Unavailable, ""), null);

        var priming = SpokenVocabulary.Compose([.. liveTerms], [], []);
        var (outcome, text, endOfTurn) = await _backend.TranscribeJudgedAsync(pcm16k, priming, cancellationToken);
        return new JudgedTranscription(Read(outcome, text, priming), endOfTurn);
    }

    /// <summary>
    /// Whether the daemon gives an end-of-turn verdict now: its turn lane is there. Read without loading anything; false when the
    /// daemon cannot be read, and for a daemon that predates the lane.
    /// </summary>
    public async Task<bool> JudgesAsync(CancellationToken cancellationToken) =>
        Available && await ReadAsync(cancellationToken) is { } status && Usable(status.Turn, status.Loaded);

    private Transcription Read(SpeechProtocol.Outcome outcome, string text, string priming)
    {
        switch (outcome)
        {
            case SpeechProtocol.Outcome.Done:
                var transcript = text.Trim();

                // Given audio with nothing recognisable in it, whisper sometimes continues the context it
                // was primed with. That arrives looking exactly like speech, so it is caught by what it is.
                if (SpokenVocabulary.IsEchoOf(transcript, priming))
                {
                    _logger.LogDebug("Speech: discarded a transcript that was the priming text coming back");
                    return new Transcription(TranscriptionKind.Heard, "");
                }

                return new Transcription(TranscriptionKind.Heard, transcript);
            case SpeechProtocol.Outcome.Unavailable:
                return new Transcription(TranscriptionKind.Unavailable, "");
            case SpeechProtocol.Outcome.Busy:
                return new Transcription(TranscriptionKind.Busy, "");
            default:
                return new Transcription(TranscriptionKind.Failed, "");
        }
    }

    /// <summary>Looks through a window for what was said and when.</summary>
    public async Task<SpeechScanResult> ScanAsync(byte[] pcm16k, CancellationToken cancellationToken)
    {
        if (!Available)
            return new SpeechScanResult { Outcome = SpeechOutcomes.Unavailable };

        var (outcome, scan) = await _backend.ScanAsync(pcm16k, cancellationToken);
        return outcome switch
        {
            SpeechProtocol.Outcome.Done => new SpeechScanResult
            {
                Outcome = SpeechOutcomes.Ok,
                Text = scan.Text,
                Tokens = [.. scan.Tokens.Select(t => new SpeechScanToken { Text = t.Text, StartMs = t.StartMs, EndMs = t.EndMs })],
            },
            SpeechProtocol.Outcome.Busy => new SpeechScanResult { Outcome = SpeechOutcomes.Busy },

            // A daemon that has no scan lane drops the request, which comes back as a failure.
            _ => new SpeechScanResult { Outcome = SpeechOutcomes.Unavailable },
        };
    }

    // ---- saying -------------------------------------------------------------------------------

    /// <summary>Says <paramref name="text"/> in <paramref name="format"/>; null when it could not be said.</summary>
    public Task<byte[]?> SayAsync(string text, string format, CancellationToken cancellationToken) =>
        Available
            ? _backend.SynthesizeAsync(text, FormatOf(format), voice: null, cancellationToken)
            : Task.FromResult<byte[]?>(null);

    /// <summary>
    /// Starts reading a turn aloud: readies the voice and returns the reader, or null when this host
    /// cannot speak, which leaves the turn unspoken.
    /// </summary>
    public SpokenTurn? Begin(
        string format, Action<string, byte[], string> emit, CancellationToken cancellationToken)
    {
        if (!Available)
            return null;

        _backend.WakeToSpeak();
        return new SpokenTurn(_backend, FormatOf(format), SpeechMimeTypes.Of(format), voice: null, emit, _logger, cancellationToken);
    }

    private static SpeechProtocol.Format FormatOf(string? format) =>
        string.Equals(format, SpeechFormats.Pcm, StringComparison.Ordinal)
            ? SpeechProtocol.Format.Pcm
            : SpeechProtocol.Format.Wav;
}
