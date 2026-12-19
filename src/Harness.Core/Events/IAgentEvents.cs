using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Events;

/// <summary>
/// What polls and streams an agent's event types as the person: for the agents served over MCP, the MCP client. The harness
/// never receives a webhook; it is reachable only on loopback, and it asks.
/// </summary>
public interface IAgentEvents
{
    /// <summary>Whether the harness reaches <paramref name="agent"/>'s events itself.</summary>
    bool Serves(string agent);

    /// <summary>One poll of a subscription, as the person; a failure the harness reads is a result with <see cref="AgentEventPoll.Failure"/>.</summary>
    Task<AgentEventPoll> PollAsync(AgentEventAsk ask, CancellationToken cancellationToken);

    /// <summary>
    /// Holds a stream open as the person until it ends, handing each frame to <paramref name="onFrame"/>. It ends when the
    /// server closes it (the person's token ran out: the caller opens it again with its cursor), when it fails, or when
    /// <paramref name="cancellationToken"/> does.
    /// </summary>
    Task<AgentEventEnd> StreamAsync(AgentEventAsk ask, Func<AgentEventFrame, Task> onFrame, CancellationToken cancellationToken);
}

/// <summary>A subscription as the server is asked about it.</summary>
public sealed record AgentEventAsk
{
    public required string Agent { get; init; }

    public required string Subject { get; init; }

    public required string Event { get; init; }

    public required JsonElement Arguments { get; init; }

    /// <summary>Where the subscription stands; null starts from now.</summary>
    public string? Cursor { get; init; }

    public int? MaxEvents { get; init; }

    /// <summary>Occurrences older than this are not replayed.</summary>
    public TimeSpan? MaxAge { get; init; }
}

/// <summary>One occurrence, as the server told it.</summary>
public sealed record AgentEventOccurrence(string EventId, string Name, DateTimeOffset At, JsonElement Data, string? Cursor);

/// <summary>Why a poll or a stream gave nothing.</summary>
public enum AgentEventFailure
{
    /// <summary>It did not fail.</summary>
    None,

    /// <summary>The harness may not act for the person until their access is back (<see cref="AgentRefusal.Lasting"/>).</summary>
    Held,

    /// <summary>The server refuses this person these arguments, or ended the subscription.</summary>
    Forbidden,

    /// <summary>The server offers no such event type, or none with these arguments.</summary>
    Gone,

    /// <summary>The server could not be asked now; the subscription tries again.</summary>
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

    /// <summary>The refusal that holds the subscription, with <see cref="AgentEventFailure.Held"/>.</summary>
    public AgentRefusal? Refusal { get; init; }
}

/// <summary>Why a stream ended: <see cref="AgentEventFailure.None"/> when the server ended it as it should.</summary>
public sealed record AgentEventEnd
{
    public static readonly AgentEventEnd Normal = new();

    public AgentEventFailure Failure { get; init; }

    /// <summary>What a person reads of a failure.</summary>
    public string? Reason { get; init; }

    /// <summary>The refusal that holds the subscription, with <see cref="AgentEventFailure.Held"/>.</summary>
    public AgentRefusal? Refusal { get; init; }
}

/// <summary>What a stream sent: an occurrence, a heartbeat, or a confirmation.</summary>
public sealed record AgentEventFrame
{
    /// <summary>The occurrence, when the frame is one.</summary>
    public AgentEventOccurrence? Occurrence { get; init; }

    /// <summary>The server's position: on a confirmation and a heartbeat.</summary>
    public string? Cursor { get; init; }

    public bool Truncated { get; init; }

    /// <summary>Set when the server ended the subscription: the stream closes after it.</summary>
    public AgentEventFailure Ended { get; init; }
}
