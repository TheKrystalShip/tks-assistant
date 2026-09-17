namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// One speaker's audio, looked through for the trigger and captured once it is heard.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nobody in a voice channel stops talking so the bot can hear its name.</b> Microphones are open
/// and conversation runs on, so waiting for a pause before reading anything reads nothing — measured,
/// a trigger arrived inside twelve seconds of one person talking without a gap. So a speaker is
/// <em>scanned</em>: every <see cref="ListeningLimits.ScanStride"/> of new speech, the last
/// <see cref="ListeningLimits.ScanWindow"/> of it is handed out to be read for the trigger, and
/// everything before a window has been read and let go.
/// </para>
/// <para>
/// <b>Finding the trigger starts a capture</b>, from just before the trigger in the window that held
/// it, and the capture runs until the speaker has been quiet for
/// <see cref="ListeningLimits.CommandQuiet"/>, reaches <see cref="ListeningLimits.MaxCommand"/>, or
/// the host calls what has been said complete. A speaker the bot is waiting on — it asked them
/// something, or they said the trigger and paused — needs no trigger: their next sound starts a
/// capture.
/// </para>
/// <para>
/// <b>Quiet is measured in the audio, not in its absence.</b> An open microphone sends frames
/// continuously, so a gap in frames is not how a sentence ends. A frame is <em>voiced</em> when its
/// loudness clears <see cref="VoicedRms"/>: the stream carries this one person's microphone and
/// nobody else's, and nothing played in the channel is sent back on it, so loudness is enough.
/// </para>
/// <para>
/// <b>Received audio is kept only as long as it can still matter</b> — the longest command plus one
/// window — in a ring that overwrites itself. Nothing is written anywhere.
/// </para>
/// <para>
/// Not thread-safe: the read loop appends while the ticker and the scan and completion reads come
/// back, so whoever holds one of these locks around every call. The clock is passed in, so every
/// rule here is tested at its edges without waiting.
/// </para>
/// </remarks>
public sealed class SpeakerListener
{
    /// <summary>16 kHz mono signed 16-bit.</summary>
    private const int BytesPerSecond = 32000;

    /// <summary>
    /// The loudness, as the RMS of 16-bit samples, above which a frame counts as somebody talking.
    /// </summary>
    /// <remarks>
    /// Low on purpose. Too low costs a scan of breathing now and then; too high misses a quiet speaker
    /// entirely. What decoded silence and noise suppression leave behind is zeros or close to them,
    /// and speech into a headset sits in the thousands.
    /// </remarks>
    public const double VoicedRms = 300;

    /// <summary>How much of a window must be voiced before it is worth reading.</summary>
    private static readonly TimeSpan MinVoiced = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The shortest window worth reading. Whisper given a second and a half of speech misreads the
    /// trigger ("Hey Movie Bart Paws"), so shorter than this is waited on rather than read.
    /// </summary>
    private static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(1);

    /// <summary>How far before the word ahead of the trigger a capture starts.</summary>
    private static readonly TimeSpan TriggerLead = TimeSpan.FromMilliseconds(200);

    /// <summary>How far before the first sound a capture without a trigger starts.</summary>
    /// <remarks>A voiced frame is found some way into the first syllable, and the syllable is the word.</remarks>
    private static readonly TimeSpan SoundLead = TimeSpan.FromMilliseconds(300);

    /// <summary>The least of a command there has to be before it is read to see whether it is complete.</summary>
    private static readonly TimeSpan MinCompletion = TimeSpan.FromMilliseconds(500);

    private readonly ulong _speakerId;
    private readonly string _speakerName;
    private readonly ulong _guildId;
    private readonly ulong _channelId;
    private readonly ListeningLimits _limits;
    private readonly byte[] _ring;

    /// <summary>Every position below is a count of bytes received from this speaker, ever.</summary>
    private long _end;

    /// <summary>Of those, how many were in voiced frames.</summary>
    private long _voiced;

    private DateTimeOffset? _lastVoicedAt;

    /// <summary>Nothing before this is read again: it ended a command, or was a command.</summary>
    private long _floor;

    private long _scannedTo;
    private long _voicedAtScan;
    private DateTimeOffset? _unscannedSince;
    private bool _scanOut;

    private bool _capturing;
    private bool _captureTriggered;
    private long _captureFrom;
    private long _captureVoicedAtStart;
    private long _capture;
    private bool _completionOut;
    private DateTimeOffset _nextCompletionAt;

    public SpeakerListener(
        ulong speakerId, string speakerName, ulong guildId, ulong channelId, ListeningLimits limits)
    {
        _speakerId = speakerId;
        _speakerName = speakerName;
        _guildId = guildId;
        _channelId = channelId;
        _limits = limits;

        TimeSpan kept = limits.MaxCommand + limits.ScanWindow + TimeSpan.FromSeconds(1);
        _ring = new byte[Bytes(kept) & ~1];
    }

    /// <summary>Whether a command is being captured from this speaker right now.</summary>
    public bool IsCapturing => _capturing;

    /// <summary>
    /// Since when this speaker has been saying things nobody has read. Null when nothing is waiting.
    /// </summary>
    /// <remarks>What a session with several speakers due orders them by, so the one kept waiting longest goes next.</remarks>
    public DateTimeOffset? UnscannedSince => _capturing ? null : _unscannedSince;

    /// <summary>
    /// Adds 16 kHz mono PCM. Returns a command when this audio takes a capture to its ceiling.
    /// </summary>
    /// <param name="mono16k">One received frame.</param>
    /// <param name="now">When it arrived.</param>
    /// <param name="attending">
    /// Whether the bot is waiting on this speaker, so that their sound needs no trigger. Asked only for
    /// a voiced frame that could start a capture.
    /// </param>
    public VoiceUtterance? Append(ReadOnlySpan<byte> mono16k, DateTimeOffset now, Func<bool> attending)
    {
        if (mono16k.IsEmpty) return null;

        long start = _end;
        Write(mono16k);

        if (Rms(mono16k) >= VoicedRms)
        {
            _voiced += mono16k.Length;
            _lastVoicedAt = now;

            if (!_capturing)
            {
                _unscannedSince ??= now;
                if (attending()) Begin(Math.Max(_floor, start - Bytes(SoundLead)), triggered: false, now);
            }
        }

        return _capturing && _end - _captureFrom >= Bytes(_limits.MaxCommand)
            ? Finish(_end, now, endedAt: now, truncated: true)
            : null;
    }

    /// <summary>
    /// The window to read for the trigger, when this speaker has said enough since the last one.
    /// Null otherwise, and while a window is already out or a command is being captured.
    /// </summary>
    public ScanTicket? TakeScan()
    {
        if (_capturing || _scanOut) return null;
        if (_end - _scannedTo < Bytes(_limits.ScanStride)) return null;
        if (_voiced - _voicedAtScan < Bytes(MinVoiced)) return null;

        long from = Math.Max(Math.Max(_floor, _end - Bytes(_limits.ScanWindow)), Oldest);
        if (_end - from < Bytes(MinWindow)) return null;

        _scanOut = true;
        byte[] audio = Read(from, _end);

        return new ScanTicket(
            new VoiceUtterance(_speakerId, _speakerName, _guildId, _channelId, audio,
                Duration(audio.Length), DateTimeOffset.MinValue),
            from, _end, _voiced);
    }

    /// <summary>
    /// What reading a window found. A trigger starts a capture from just before it; a window the
    /// recogniser did not get to is left unread, to be offered again with more audio in it.
    /// </summary>
    public void Scanned(ScanTicket ticket, VoiceScanResult result, DateTimeOffset now)
    {
        _scanOut = false;

        if (result.Outcome == VoiceScanOutcome.Busy) return;

        // A capture that started while this was being read — the bot was waiting on this speaker —
        // already holds the audio; its own reading finds the trigger if there was one.
        if (_capturing) return;

        _scannedTo = ticket.To;
        _voicedAtScan = ticket.Voiced;
        _unscannedSince = _voiced > ticket.Voiced ? now : null;

        if (result.Outcome != VoiceScanOutcome.Triggered) return;

        long from = ticket.From + Bytes(result.CaptureFrom) - Bytes(TriggerLead);
        Begin(Math.Clamp(from, Math.Max(ticket.From, _floor), ticket.To), triggered: true, now);
    }

    /// <summary>
    /// Ends the command being captured when its speaker has gone quiet — or at once when
    /// <paramref name="force"/> is set, which is what leaving the channel means.
    /// </summary>
    /// <remarks>
    /// Null when there is nothing to end, and also when a capture nobody triggered turns out to have
    /// held no speech — a cough into a window the bot was waiting in is not an answer, and handing it
    /// over would spend the window on it.
    /// </remarks>
    public VoiceUtterance? Close(DateTimeOffset now, bool force = false)
    {
        if (!_capturing) return null;

        bool quiet = _lastVoicedAt is not { } voiced || now - voiced >= _limits.CommandQuiet;
        if (!force && !quiet) return null;

        return Finish(_end, now, endedAt: _lastVoicedAt ?? now, truncated: false);
    }

    /// <summary>
    /// The command so far, to be read for whether it is already complete, at most once every
    /// <paramref name="every"/>. Null while one is out, and when there is too little to read.
    /// </summary>
    public CompletionTicket? TakeCompletion(DateTimeOffset now, TimeSpan every)
    {
        if (!_capturing || _completionOut || now < _nextCompletionAt) return null;
        if (_end - _captureFrom < Bytes(MinCompletion)) return null;

        _completionOut = true;
        _nextCompletionAt = now + every;

        byte[] audio = Read(_captureFrom, _end);
        TimeSpan duration = Duration(audio.Length);

        return new CompletionTicket(
            new VoiceUtterance(_speakerId, _speakerName, _guildId, _channelId, audio, duration,
                now - duration, Partial: true, Triggered: _captureTriggered),
            _capture, _end);
    }

    /// <summary>
    /// What reading the command so far found. Complete ends the capture where that reading ended —
    /// whatever the speaker has said since is the room's again, and is scanned like anything else.
    /// </summary>
    public VoiceUtterance? Completed(CompletionTicket ticket, bool complete, DateTimeOffset now)
    {
        if (ticket.Capture != _capture) return null;

        _completionOut = false;
        if (!complete || !_capturing) return null;

        return Finish(ticket.To, now, endedAt: now, truncated: false);
    }

    private void Begin(long from, bool triggered, DateTimeOffset now)
    {
        _capturing = true;
        _captureTriggered = triggered;
        _captureFrom = Math.Max(from, Oldest);
        _captureVoicedAtStart = _voiced;
        _capture++;
        _completionOut = false;
        _nextCompletionAt = now;
    }

    private VoiceUtterance? Finish(long to, DateTimeOffset now, DateTimeOffset endedAt, bool truncated)
    {
        byte[] audio = Read(_captureFrom, to);
        bool spoke = _captureTriggered || _voiced - _captureVoicedAtStart >= Bytes(MinVoiced);

        _capturing = false;
        _floor = to;
        _scannedTo = to;
        _voicedAtScan = _voiced;
        _unscannedSince = null;

        if (!spoke) return null;

        TimeSpan duration = Duration(audio.Length);
        return new VoiceUtterance(
            _speakerId, _speakerName, _guildId, _channelId, audio, duration, endedAt - duration,
            Truncated: truncated, Triggered: _captureTriggered);
    }

    /// <summary>The oldest position the ring still holds.</summary>
    private long Oldest => Math.Max(0, _end - _ring.Length);

    private void Write(ReadOnlySpan<byte> data)
    {
        // A frame larger than the whole ring keeps only its tail, which is all the ring could hold.
        if (data.Length > _ring.Length) data = data[^_ring.Length..];

        int at = (int)(_end % _ring.Length);
        int first = Math.Min(data.Length, _ring.Length - at);
        data[..first].CopyTo(_ring.AsSpan(at));
        data[first..].CopyTo(_ring);

        _end += data.Length;
    }

    private byte[] Read(long from, long to)
    {
        from = Math.Max(from, Oldest);
        if (to <= from) return [];

        var copy = new byte[to - from];
        int at = (int)(from % _ring.Length);
        int first = (int)Math.Min(copy.Length, _ring.Length - at);
        _ring.AsSpan(at, first).CopyTo(copy);
        _ring.AsSpan(0, copy.Length - first).CopyTo(copy.AsSpan(first));
        return copy;
    }

    /// <summary>The loudness of 16-bit samples, as their root mean square.</summary>
    public static double Rms(ReadOnlySpan<byte> mono16k)
    {
        int samples = mono16k.Length / 2;
        if (samples == 0) return 0;

        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            short sample = (short)(mono16k[i * 2] | (mono16k[i * 2 + 1] << 8));
            sum += sample * (double)sample;
        }

        return Math.Sqrt(sum / samples);
    }

    /// <summary>Whole samples only, so a position never lands between the two bytes of one.</summary>
    private static long Bytes(TimeSpan span) => (long)(span.TotalSeconds * BytesPerSecond) & ~1L;

    private static TimeSpan Duration(long bytes) => TimeSpan.FromSeconds(bytes / (double)BytesPerSecond);
}

/// <summary>A window handed out to be read for the trigger, and where in the speaker's audio it lies.</summary>
/// <param name="Window">The audio.</param>
/// <param name="From">Where it starts, in bytes received from this speaker.</param>
/// <param name="To">Where it ends.</param>
/// <param name="Voiced">How many voiced bytes had been received when it was taken.</param>
public sealed record ScanTicket(VoiceUtterance Window, long From, long To, long Voiced);

/// <summary>A command so far, handed out to be read for whether it is complete.</summary>
/// <param name="SoFar">The audio, marked partial.</param>
/// <param name="Capture">Which capture it belongs to, so a late answer cannot end the next one.</param>
/// <param name="To">Where it ends, which is where the command ends if it is complete.</param>
public sealed record CompletionTicket(VoiceUtterance SoFar, long Capture, long To);
