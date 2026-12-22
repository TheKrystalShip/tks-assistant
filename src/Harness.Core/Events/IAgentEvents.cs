using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Events;

/// <summary>
/// What polls an agent's event types as the person: for the agents served over MCP, the MCP client. The harness
/// never receives a webhook; it is reachable only on loopback, and it asks.
/// </summary>
public interface IAgentEvents
{
    /// <summary>Whether the harness reaches <paramref name="agent"/>'s events itself.</summary>
    bool Serves(string agent);

    /// <summary>One poll of an event type, as the person; a failure the harness reads is a result with <see cref="AgentEventPoll.Failure"/>.</summary>
    Task<AgentEventPoll> PollAsync(AgentEventAsk ask, CancellationToken cancellationToken);
}

/// <summary>What the server is asked for: an event type, narrowed by its arguments, from a position.</summary>
public sealed record AgentEventAsk
{
    public required string Agent { get; init; }

    public required string Subject { get; init; }

    public required string Event { get; init; }

    public required JsonElement Arguments { get; init; }

    /// <summary>Where the last poll stood; null starts from now.</summary>
    public string? Cursor { get; init; }

    public int? MaxEvents { get; init; }

    /// <summary>Occurrences older than this are not replayed.</summary>
    public TimeSpan? MaxAge { get; init; }
}

/// <summary>One occurrence, as the server told it.</summary>
public sealed record AgentEventOccurrence(string EventId, string Name, DateTimeOffset At, JsonElement Data, string? Cursor);

/// <summary>Why a poll gave nothing.</summary>
public enum AgentEventFailure
{
    /// <summary>It did not fail.</summary>
    None,

    /// <summary>The harness may not act for the person until their access is back (<see cref="AgentRefusal.Lasting"/>).</summary>
    Held,

    /// <summary>The server refuses this person these arguments.</summary>
    Forbidden,

    /// <summary>The server offers no such event type, or none with these arguments.</summary>
    Gone,

    /// <summary>The server could not be asked now; the next poll asks again.</summary>
    Unavailable,
}

/// <summary>What one poll answered.</summary>
public sealed record AgentEventPoll
{
    public IReadOnlyList<AgentEventOccurrence> Events { get; init; } = [];

    public string? Cursor { get; init; }

    /// <summary>The server started from a later position than the cursor named: occurrences may have been skipped.</summary>
    public bool Truncated { get; init; }

    public bool HasMore { get; init; }

    /// <summary>How long the server asks to wait before the next poll.</summary>
    public TimeSpan? Next { get; init; }

    public AgentEventFailure Failure { get; init; }

    /// <summary>What a person reads of a failure.</summary>
    public string? Reason { get; init; }

    /// <summary>The refusal that holds the person's access, with <see cref="AgentEventFailure.Held"/>.</summary>
    public AgentRefusal? Refusal { get; init; }
}
