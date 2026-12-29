using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// The one utterance of a session that is not over: held because it may go on (<see cref="Turns"/> empty), or opened a
/// provisional turn the person may still go on from. The audio is the joined audio of its segments, kept in memory.
/// </summary>
internal sealed class OpenUtterance
{
    /// <summary>The ids of the utterance's segments, the newest the client holds among them.</summary>
    public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

    /// <summary>The joined audio of the segments; null for an utterance that came as text.</summary>
    public byte[]? Pcm { get; set; }

    /// <summary>What the utterance's words are so far.</summary>
    public string Heard { get; set; } = "";

    /// <summary>The provisional turns the utterance opened, oldest first; they wait on <see cref="Gate"/>.</summary>
    public List<HarnessTurn> Turns { get; } = [];

    /// <summary>What the utterance's provisional turns wait on: a settle completes it.</summary>
    public ProvisionalGate Gate { get; } = new();
}

/// <summary>The surface that holds a session: the person as it was said to be theirs last, and whether they are there.</summary>
internal interface IVoiceHolder
{
    AcpOpening Opening { get; }

    /// <summary>Whether the surface is there: one that is gone may come back, for a while.</summary>
    bool IsHere { get; }
}

/// <summary>One open session and what the harness keeps beside it.</summary>
/// <param name="info">The session as everybody is told it.</param>
/// <param name="opened">What it was opened with.</param>
/// <param name="holder">Who holds it.</param>
/// <param name="touched">When its holder was there last.</param>
internal sealed class LiveVoice(VoiceSession info, VoiceOpen opened, IVoiceHolder holder, DateTimeOffset touched)
{
    /// <summary>Held while an utterance is heard, so the session's one open utterance is changed by one segment at a time.</summary>
    public SemaphoreSlim Serial { get; } = new(1, 1);

    /// <summary>The utterance that is not over; guarded by <see cref="Serial"/>.</summary>
    public OpenUtterance? Open { get; set; }

    /// <summary>Whether the session has ended; set under <see cref="Serial"/>.</summary>
    public bool Ended { get; set; }

    public VoiceOpen Opened { get; } = opened;

    /// <summary>What reads the session's own words; null until it is needed, and for a session without any.</summary>
    public VoiceMatcher? Matcher { get; set; }

    /// <summary>The surface that has the microphone.</summary>
    public IVoiceHolder Holder { get; private set; } = holder;

    /// <summary>The person speaks from <paramref name="surface"/>. The session is that surface's once the one that held it is gone.</summary>
    public void SpokenFrom(IVoiceHolder surface)
    {
        if (!Holder.IsHere)
            Holder = surface;
    }

    /// <summary>The most utterance ids a session remembers, for the ones that continue an earlier one.</summary>
    internal const int MaxUtterances = 64;

    public VoiceSession Info { get; } = info;

    public DateTimeOffset Touched { get; set; } = touched;

    public List<string> Utterances { get; } = [];

    /// <summary>
    /// How many times each waiting ask has been put again for want of a clear yes or no, and each question a turn ended with
    /// for want of an answer that was heard.
    /// </summary>
    public Dictionary<string, int> Reasks { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The voice sessions: one per person and agent, on one conversation. Opening another moves the session, and one whose surface has
/// been gone for <see cref="HarnessOptions.VoiceGone"/> ends.
/// </summary>
/// <remarks>
/// The sessions are held in memory. A restart of the harness ends them, and a client that speaks into an ended session is refused with
/// <c>voice-closed</c>.
/// </remarks>
internal sealed class VoiceSessions(IOptions<HarnessOptions> options, TimeProvider clock, PersonEvents events)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Subject), LiveVoice> _open = [];

    /// <summary>Raised, outside any lock, when somebody opened a session, and so is about to speak.</summary>
    public event Action? Opened;

    /// <summary>Raised, outside any lock, once a session has ended whatever the reason: what it still held goes with it.</summary>
    public event Action<string, string, LiveVoice>? Ended;

    private readonly record struct Told(string Plugin, string Subject, PersonEvent Event, LiveVoice? Over = null);

    /// <summary>Whether anyone has a session open.</summary>
    public bool AnyOpen
    {
        get
        {
            var gone = options.Value.VoiceGone;
            var now = clock.GetUtcNow();
            lock (_gate)
                return _open.Values.Any(live => gone <= TimeSpan.Zero || live.Holder.IsHere || now - live.Touched < gone);
        }
    }

    /// <summary>Opens a session for the person, ending the one it moves with <see cref="VoiceCloseReasons.Moved"/>.</summary>
    public VoiceSession Open(
        string plugin, string subject, VoiceOpen body, IVoiceHolder holder, IReadOnlyList<VoiceCommand> commands,
        VoiceEndpointingSettings? endpointing = null)
    {
        var now = clock.GetUtcNow();
        var info = new VoiceSession
        {
            SessionId = "vs_" + Guid.NewGuid().ToString("N"),
            ConversationId = body.ConversationId,
            Opener = body.Opener,
            OpenedAt = now,
            Speak = body.Speak ?? false,
            SpeechFormat = string.IsNullOrEmpty(body.SpeechFormat) ? SpeechFormats.Wav : body.SpeechFormat,
            Commands = commands,
            Endpointing = endpointing,
        };

        List<Told> told;
        lock (_gate)
        {
            told = Expired(now);
            if (_open.TryGetValue((plugin, subject), out var before))
                told.Add(new Told(plugin, subject, Closed(before.Info, VoiceCloseReasons.Moved), before));
            _open[(plugin, subject)] = new LiveVoice(info, body, holder, now);
            told.Add(new Told(plugin, subject, new VoiceOpenedEvent { Session = info }));
        }

        Tell(told);
        Opened?.Invoke();
        return info;
    }

    /// <summary>The person's session, reached for now; null when none is open.</summary>
    public LiveVoice? Reach(string plugin, string subject)
    {
        var now = clock.GetUtcNow();
        List<Told> told;
        LiveVoice? live;
        lock (_gate)
        {
            told = Expired(now);
            live = _open.GetValueOrDefault((plugin, subject));
            if (live is not null)
                live.Touched = now;
        }

        Tell(told);
        return live;
    }

    /// <summary>Ends the person's session; false when none was open.</summary>
    public bool Close(string plugin, string subject, string reason)
    {
        Told told;
        lock (_gate)
        {
            if (!_open.Remove((plugin, subject), out var live))
                return false;
            told = new Told(plugin, subject, Closed(live.Info, reason), live);
        }

        Tell([told]);
        return true;
    }

    /// <summary>Ends every session whose surface has been gone too long; a host calls it on a timer.</summary>
    public void Sweep()
    {
        List<Told> told;
        lock (_gate)
            told = Expired(clock.GetUtcNow());
        Tell(told);
    }

    /// <summary>Tells whoever follows the person of their session.</summary>
    public void Say(string plugin, string subject, PersonEvent happened) => Tell([new Told(plugin, subject, happened)]);

    // Ends the sessions whose surface has been gone too long. Called under the lock.
    private List<Told> Expired(DateTimeOffset now)
    {
        var told = new List<Told>();
        var gone = options.Value.VoiceGone;
        if (gone <= TimeSpan.Zero)
            return told;

        foreach (var live in _open.Values.Where(l => l.Holder.IsHere))
            live.Touched = now;
        foreach (var (key, live) in _open.Where(o => now - o.Value.Touched >= gone).ToList())
        {
            _open.Remove(key);
            told.Add(new Told(key.Plugin, key.Subject, Closed(live.Info, VoiceCloseReasons.Gone), live));
        }

        return told;
    }

    private static VoiceClosedEvent Closed(VoiceSession session, string reason) =>
        new() { SessionId = session.SessionId, ConversationId = session.ConversationId, Reason = reason };

    private void Tell(List<Told> told)
    {
        foreach (var (plugin, subject, happened, over) in told)
        {
            events.Publish(plugin, subject, happened);
            if (over is not null)
                Ended?.Invoke(plugin, subject, over);
        }
    }
}
