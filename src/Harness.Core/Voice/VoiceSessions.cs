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

/// <summary>One open session and what the harness keeps beside it.</summary>
internal sealed class LiveVoice(VoiceSession info, VoiceOpen opened, DateTimeOffset touched)
{
    /// <summary>Held while an utterance is heard, so the session's one open utterance is changed by one segment at a time.</summary>
    public SemaphoreSlim Serial { get; } = new(1, 1);

    /// <summary>The utterance that is not over; guarded by <see cref="Serial"/>.</summary>
    public OpenUtterance? Open { get; set; }

    /// <summary>Whether the session has ended; set under <see cref="Serial"/>.</summary>
    public bool Ended { get; set; }

    /// <summary>What the session was opened with, the front-set fields of a turn among it.</summary>
    public VoiceOpen Opened { get; } = opened;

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
/// The voice sessions: one per person and agent, on one conversation. Opening another moves the session, and a host's session
/// that no call reached for <see cref="HarnessOptions.VoiceGone"/> ends as gone.
/// </summary>
/// <remarks>
/// The sessions are held in memory. A restart of the harness ends them, and a client that calls an ended session is told
/// <c>409 voice-closed</c> and opens it again.
/// </remarks>
internal sealed class VoiceSessions(IOptions<HarnessOptions> options, TimeProvider clock, PersonEvents events)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Subject), LiveVoice> _open = [];

    /// <summary>Raised, outside any lock, with every frame published: what an embedding app hears as signals.</summary>
    public event Action<string, string, HarnessFrame>? Published;

    /// <summary>Raised, outside any lock, once a session has ended whatever the reason: what it still held goes with it.</summary>
    public event Action<string, string, LiveVoice>? Ended;

    private readonly record struct Told(string Plugin, string Subject, HarnessFrame Frame, LiveVoice? Over = null);

    /// <summary>Whether anyone has a session open.</summary>
    public bool AnyOpen
    {
        get
        {
            var gone = options.Value.VoiceGone;
            var now = clock.GetUtcNow();
            lock (_gate)
                return _open.Values.Any(live => gone <= TimeSpan.Zero || now - live.Touched < gone);
        }
    }

    /// <summary>Opens a session for the person, ending the one it moves with <see cref="VoiceCloseReasons.Moved"/>.</summary>
    public VoiceSession Open(
        string plugin, string subject, VoiceOpen body, IReadOnlyList<VoiceCommand> commands, VoiceEndpointingSettings? endpointing = null)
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
                told.Add(new Told(plugin, subject, ClosedFrame(before.Info, VoiceCloseReasons.Moved), before));
            _open[(plugin, subject)] = new LiveVoice(info, body, now);
            told.Add(new Told(plugin, subject, new VoiceOpenedEvent { Session = info }));
        }

        Tell(told);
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
            told = new Told(plugin, subject, ClosedFrame(live.Info, reason), live);
        }

        Tell([told]);
        return true;
    }

    /// <summary>Ends every session no call reached for the gone window; a host calls it on a timer.</summary>
    public void Sweep()
    {
        List<Told> told;
        lock (_gate)
            told = Expired(clock.GetUtcNow());
        Tell(told);
    }

    /// <summary>Tells the person's event stream, and whoever listens in process, of a frame of their session.</summary>
    public void Say(string plugin, string subject, HarnessFrame frame) => Tell([new Told(plugin, subject, frame)]);

    // Ends the sessions past the gone window. Called under the lock.
    private List<Told> Expired(DateTimeOffset now)
    {
        var told = new List<Told>();
        var gone = options.Value.VoiceGone;
        if (gone <= TimeSpan.Zero)
            return told;

        foreach (var (key, live) in _open.Where(o => now - o.Value.Touched >= gone).ToList())
        {
            _open.Remove(key);
            told.Add(new Told(key.Plugin, key.Subject, ClosedFrame(live.Info, VoiceCloseReasons.Gone), live));
        }

        return told;
    }

    private static VoiceClosedEvent ClosedFrame(VoiceSession session, string reason) =>
        new() { SessionId = session.SessionId, ConversationId = session.ConversationId, Reason = reason };

    private void Tell(List<Told> told)
    {
        foreach (var (plugin, subject, frame, over) in told)
        {
            events.Publish(plugin, subject, frame);
            Published?.Invoke(plugin, subject, frame);
            if (over is not null)
                Ended?.Invoke(plugin, subject, over);
        }
    }
}
