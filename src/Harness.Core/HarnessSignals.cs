using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness;

/// <summary>The kinds of <see cref="HarnessSignal"/>.</summary>
public static class SignalTypes
{
    /// <summary>Work may be waiting for the agent: a turn ended or a wake was held in an inbox. Read <c>work</c>.</summary>
    public const string WorkChanged = "work.changed";

    /// <summary>
    /// A schedule or a monitor was made, removed or ran, or a notice with a time ahead was made: the next due time may have
    /// moved.
    /// </summary>
    public const string ClockChanged = "clock.changed";

    /// <summary>A notice became due; read the person's notices.</summary>
    public const string NoticeDue = "notice.due";
}

/// <summary>
/// A change an embedding app learns of from <see cref="LocalHarness.NextSignalsAsync"/>. It names what to read again, and
/// carries no content beyond that.
/// </summary>
/// <param name="Type">One of <see cref="SignalTypes"/>.</param>
/// <param name="Plugin"><c>work.changed</c> and <c>notice.due</c>: the agent concerned.</param>
/// <param name="Subject"><c>notice.due</c>: the person the notice is for.</param>
/// <param name="NoticeId"><c>notice.due</c>: the notice (<see cref="NoticeDueEvent.NoticeId"/>).</param>
/// <param name="Kind"><c>notice.due</c>: the notice's kind (<see cref="NoticeKinds"/>).</param>
/// <param name="ConversationId"><c>notice.due</c>: the conversation the notice is about.</param>
/// <param name="TurnId"><c>notice.due</c>: the turn the notice is about.</param>
public sealed record HarnessSignal(
    string Type, string? Plugin = null, string? Subject = null, string? NoticeId = null, string? Kind = null,
    string? ConversationId = null, string? TurnId = null);

/// <summary>
/// The changes of the harness's work, schedules and notices, held until the app reads them. One signal of a kind stands for
/// all that came before it unread: <c>work.changed</c> once per agent, <c>clock.changed</c> once, <c>notice.due</c> once per
/// notice. Past <see cref="MaxNotices"/> unread notices the oldest are left out; the person's notices list holds them all.
/// </summary>
internal sealed class HarnessSignals
{
    /// <summary>The most unread <c>notice.due</c> signals held.</summary>
    internal const int MaxNotices = 256;

    private readonly Lock _gate = new();
    private readonly List<HarnessSignal> _pending = [];
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HarnessSignals(TurnManager turns, ScheduleBook schedules, NoticeBook notices)
    {
        turns.WorkChanged += plugin => Add(new HarnessSignal(SignalTypes.WorkChanged, plugin));
        schedules.Changed += () => Add(new HarnessSignal(SignalTypes.ClockChanged));
        notices.Changed += () => Add(new HarnessSignal(SignalTypes.ClockChanged));
        notices.Announced += (plugin, subject, due) => Add(new HarnessSignal(
            SignalTypes.NoticeDue, plugin, subject, due.NoticeId, due.Kind, due.ConversationId, due.TurnId));
    }

    /// <summary>Hears the monitors: a monitor made, stopped, answered or woken may move the next due time.</summary>
    public void Watch(Monitors.MonitorBook monitors) => monitors.Changed += () => Add(new HarnessSignal(SignalTypes.ClockChanged));

    private void Add(HarnessSignal signal)
    {
        lock (_gate)
        {
            if (!_pending.Contains(signal))
                _pending.Add(signal);
            while (_pending.Count(s => s.Type == SignalTypes.NoticeDue) > MaxNotices)
                _pending.RemoveAt(_pending.FindIndex(s => s.Type == SignalTypes.NoticeDue));
            var woken = _arrived;
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            woken.TrySetResult();
        }
    }

    /// <summary>Takes what is pending; when nothing is, waits up to <paramref name="wait"/> for something to arrive.</summary>
    public async Task<IReadOnlyList<HarnessSignal>> NextAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        Task arrived;
        lock (_gate)
        {
            if (_pending.Count > 0 || wait <= TimeSpan.Zero)
                return Take();
            arrived = _arrived.Task;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(arrived, Task.Delay(wait, waiting.Token));
        await waiting.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return Take();
    }

    private List<HarnessSignal> Take()
    {
        var taken = _pending.ToList();
        _pending.Clear();
        return taken;
    }
}
