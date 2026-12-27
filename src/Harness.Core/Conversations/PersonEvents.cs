using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>A conversation's switches stand elsewhere now, on whichever surface they were changed.</summary>
/// <param name="Think">Whether the conversation's next turn reasons first.</param>
/// <param name="Mode">The mode it is in; null for an agent that offers none.</param>
internal sealed record SwitchesChanged(string ConversationId, bool Think, string? Mode, string? Model = null) : PersonEvent;

/// <summary>A conversation's own rules changed, on whichever surface.</summary>
internal sealed record RulesChanged(string ConversationId, IReadOnlyList<ConversationRule> Rules) : PersonEvent;

/// <summary>
/// What happens to every person, each person's in a log of their own that any number of their surfaces follow.
/// </summary>
/// <remarks>
/// A person's surfaces share conversations, and a change made through one is news to the rest: a conversation begun, a turn recorded,
/// a switch flipped, a change made or settled, an ask waiting or answered. The events say what to read again and no more. A log
/// belongs to an agent and a person, is held in memory, and is bounded.
/// </remarks>
internal sealed class PersonEvents(IOptions<HarnessOptions> options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Subject), (EventLog<PersonEvent> Log, DateTimeOffset At)> _logs = [];

    /// <summary>Tells whoever follows the person.</summary>
    public void Publish(string plugin, string subject, PersonEvent happened)
    {
        Follow(plugin, subject).Add(happened);
        Prune();
    }

    /// <summary>Whether a surface of the person follows them now. One that only watches is none (<see cref="AcpOpening.Watches"/>).</summary>
    public bool Followed(string plugin, string subject)
    {
        lock (_gate)
            return _logs.TryGetValue((plugin, subject), out var kept) && kept.Log.Followed;
    }

    /// <summary>The person's log, made on first use.</summary>
    public EventLog<PersonEvent> Follow(string plugin, string subject)
    {
        lock (_gate)
        {
            var log = _logs.TryGetValue((plugin, subject), out var kept) ? kept.Log : new EventLog<PersonEvent>(options.Value.MaxPersonEvents);
            _logs[(plugin, subject)] = (log, clock.GetUtcNow());
            return log;
        }
    }

    // A log nobody reads and nothing was added to for the retention window goes, so the map holds the people who are active.
    private void Prune()
    {
        var cutoff = clock.GetUtcNow() - options.Value.LogRetention;
        lock (_gate)
            foreach (var key in _logs.Where(l => l.Value.At < cutoff && l.Value.Log.Readers == 0).Select(l => l.Key).ToList())
                _logs.Remove(key);
    }
}
