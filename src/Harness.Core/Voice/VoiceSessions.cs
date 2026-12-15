using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Voice;

/// <summary>One open session and what the harness keeps beside it.</summary>
internal sealed class LiveVoice(VoiceSession info, VoiceOpen opened, DateTimeOffset touched)
{
    /// <summary>What the session was opened with, the front-set fields of a turn among it.</summary>
    public VoiceOpen Opened { get; } = opened;

    /// <summary>The most utterance ids a session remembers, for the ones that continue an earlier one.</summary>
    internal const int MaxUtterances = 64;

    public VoiceSession Info { get; } = info;

    public DateTimeOffset Touched { get; set; } = touched;

    public List<string> Utterances { get; } = [];

    /// <summary>How many times each waiting ask has been put again for want of a clear yes or no.</summary>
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

    private readonly record struct Told(string Plugin, string Subject, HarnessFrame Frame);

    /// <summary>Opens a session for the person, ending the one it moves with <see cref="VoiceCloseReasons.Moved"/>.</summary>
    public VoiceSession Open(string plugin, string subject, VoiceOpen body, IReadOnlyList<VoiceCommand> commands)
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
            Acknowledge = body.Acknowledge ?? false,
            Commands = commands,
        };

        List<Told> told;
        lock (_gate)
        {
            told = Expired(now);
            if (_open.TryGetValue((plugin, subject), out var before))
                told.Add(new Told(plugin, subject, ClosedFrame(before.Info, VoiceCloseReasons.Moved)));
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
            told = new Told(plugin, subject, ClosedFrame(live.Info, reason));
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
            told.Add(new Told(key.Plugin, key.Subject, ClosedFrame(live.Info, VoiceCloseReasons.Gone)));
        }

        return told;
    }

    private static VoiceClosedEvent ClosedFrame(VoiceSession session, string reason) =>
        new() { SessionId = session.SessionId, ConversationId = session.ConversationId, Reason = reason };

    private void Tell(List<Told> told)
    {
        foreach (var (plugin, subject, frame) in told)
        {
            events.Publish(plugin, subject, frame);
            Published?.Invoke(plugin, subject, frame);
        }
    }
}
