namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// Counts what happens to speech on its way to being a request, so a failure can be located.
/// </summary>
/// <remarks>
/// <para>
/// <b>"It didn't hear me" has several causes and they need telling apart.</b> Nothing was scanned,
/// the recogniser was too busy to scan, the trigger was never read, the command was not recognised,
/// or nothing could be answered — and from inside a voice channel all of them are the same silence.
/// Without these numbers the only way to find out which is to switch on transcript logging, which
/// writes down every private word said in the room to diagnose a problem that is usually one phrase.
/// </para>
/// <para>
/// <b>Counts, not content.</b> Nothing here holds anything anybody said, which is what makes it safe
/// to have on always — and it is the reason this is worth having rather than being a weaker version of
/// the log.
/// </para>
/// <para>
/// Host-wide and since the process started, not per channel or per join. The question it answers is
/// whether recognition is working on this host, which is not a thing that varies by guild.
/// </para>
/// </remarks>
public interface IVoiceTally
{
    /// <summary>A window of somebody talking was read for the trigger.</summary>
    void Scanned();

    /// <summary>A window was offered and the recogniser was too busy to read it.</summary>
    void ScanBusy();

    /// <summary>A scan found the trigger.</summary>
    void Triggered();

    /// <summary>A command was captured and read.</summary>
    void Captured();

    /// <summary>The recogniser found words in a captured command.</summary>
    void Recognised();

    /// <summary>The words were addressed to the bot, whether by trigger or as a continuation.</summary>
    void Addressed();

    /// <summary>A complete request was handed on to be answered.</summary>
    void Answered();

    /// <summary>A request was acted on before its speaker stopped talking, because it was already whole.</summary>
    void CompletedEarly();

    /// <summary>The recogniser handed back the vocabulary it was primed with instead of speech.</summary>
    void Echoed();

    /// <summary>The counts as they stand.</summary>
    VoiceCounts Read();
}

/// <summary>
/// What became of everything heard.
/// </summary>
/// <param name="Scanned">Windows read for the trigger.</param>
/// <param name="ScanBusy">Windows the recogniser was too busy to read, each offered again later.</param>
/// <param name="Triggered">Scans that found the trigger.</param>
/// <param name="Captured">Commands captured and read.</param>
/// <param name="Recognised">Those the recogniser found any words in.</param>
/// <param name="Addressed">Those addressed to the bot.</param>
/// <param name="Answered">Complete requests handed on.</param>
/// <param name="CompletedEarly">Requests acted on before their speaker went quiet.</param>
/// <param name="Echoed">Transcripts discarded as the primed vocabulary coming back.</param>
public sealed record VoiceCounts(
    long Scanned, long ScanBusy, long Triggered, long Captured, long Recognised, long Addressed,
    long Answered, long CompletedEarly, long Echoed)
{
    /// <summary>
    /// The one-line reading of these numbers, for somebody who is not going to interpret them.
    /// </summary>
    /// <remarks>
    /// Each case is a different thing to go and do, which is the entire point of counting separately.
    /// Deliberately says nothing when the numbers are healthy: a diagnosis printed beside a working
    /// system is noise, and a diagnosis on two scans is a guess.
    /// </remarks>
    public string? Diagnosis => this switch
    {
        { Scanned: < 5, ScanBusy: < 5 } => null,
        { Scanned: 0 } => "Nothing has been read for the trigger — check the speech daemon answers scans.",
        _ when ScanBusy > Scanned => "The recogniser is too busy to look for the trigger most of the time, "
                                     + "so being addressed may be missed or noticed late.",
        { Triggered: 0, Captured: 0 } => "People are being heard but the trigger has never been read — "
                                         + "switch on transcript logging at debug level to see how the phrase "
                                         + "is being heard, then add that spelling.",
        { Captured: > 0, Answered: 0 } => "The bot is being addressed but no request completes — people may be "
                                          + "pausing long enough to be cut off mid-sentence.",
        _ => null,
    };
}

/// <summary>The counts, kept in memory for the life of the process.</summary>
public sealed class VoiceTally : IVoiceTally
{
    private long _scanned, _scanBusy, _triggered, _captured, _recognised, _addressed, _answered,
        _completedEarly, _echoed;

    public void Scanned() => Interlocked.Increment(ref _scanned);
    public void ScanBusy() => Interlocked.Increment(ref _scanBusy);
    public void Triggered() => Interlocked.Increment(ref _triggered);
    public void Captured() => Interlocked.Increment(ref _captured);
    public void Recognised() => Interlocked.Increment(ref _recognised);
    public void Addressed() => Interlocked.Increment(ref _addressed);
    public void Answered() => Interlocked.Increment(ref _answered);
    public void CompletedEarly() => Interlocked.Increment(ref _completedEarly);
    public void Echoed() => Interlocked.Increment(ref _echoed);

    public VoiceCounts Read() => new(
        Interlocked.Read(ref _scanned),
        Interlocked.Read(ref _scanBusy),
        Interlocked.Read(ref _triggered),
        Interlocked.Read(ref _captured),
        Interlocked.Read(ref _recognised),
        Interlocked.Read(ref _addressed),
        Interlocked.Read(ref _answered),
        Interlocked.Read(ref _completedEarly),
        Interlocked.Read(ref _echoed));
}
