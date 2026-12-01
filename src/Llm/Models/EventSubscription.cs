using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>What came of one occurrence of a subscription, or of a gap in what its server held.</summary>
/// <param name="At">When it was handled.</param>
/// <param name="EventId">The occurrence's id; null on a gap.</param>
/// <param name="Outcome"><c>woke</c>, <c>opened</c>, <c>truncated</c>, <c>failed</c> or <c>suspended</c>.</param>
/// <param name="Detail">What a person reads of it.</param>
public sealed record EventRun(DateTimeOffset At, string? EventId, string Outcome, string? Detail);

/// <summary>
/// A person's subscription to an event type of an agent's MCP server, as the harness keeps it: what it follows, the
/// cursor it resumes from, the ids it has already delivered, and what came of its latest occurrences. The harness polls or
/// streams the server as the person and puts each new occurrence in a conversation's inbox.
/// </summary>
public sealed record EventSubscriptionRecord
{
    /// <summary>Its id, unique under the agent.</summary>
    public required string Id { get; init; }

    /// <summary>The agent it follows.</summary>
    public required string Plugin { get; init; }

    /// <summary>The person it is for; every poll runs as them.</summary>
    public required string Subject { get; init; }

    public string DisplayName { get; init; } = "";

    /// <summary>The IANA zone of the person when they made it.</summary>
    public string Zone { get; init; } = "UTC";

    /// <summary>The conversation an occurrence wakes; null opens a conversation of its own for each.</summary>
    public string? ConversationId { get; init; }

    /// <summary>The event type's name at the server.</summary>
    public required string Event { get; init; }

    /// <summary>The event type's title, as the person reads a wake.</summary>
    public string EventTitle { get; init; } = "";

    /// <summary>A short name the person reads.</summary>
    public string Title { get; init; } = "";

    /// <summary>The arguments in words.</summary>
    public string Filter { get; init; } = "";

    /// <summary>The arguments the event type was subscribed with.</summary>
    public JsonElement Arguments { get; init; }

    /// <summary><c>poll</c> or <c>push</c>.</summary>
    public string Delivery { get; init; } = "poll";

    /// <summary>The server's cursor after the latest occurrence handled; null before the first answer.</summary>
    public string? Cursor { get; init; }

    /// <summary>When the server asked to be polled next; null polls at once.</summary>
    public DateTimeOffset? NextPollAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? RemovedAt { get; init; }

    public string? RemovedBy { get; init; }

    /// <summary>Why nothing is delivered now (the person's grant ended); null while it delivers.</summary>
    public string? Suspended { get; init; }

    /// <summary>The ids of the latest occurrences delivered, which a repeat is dropped against; oldest first.</summary>
    public IReadOnlyList<string> Seen { get; init; } = [];

    /// <summary>What came of the latest occurrences, oldest first.</summary>
    public IReadOnlyList<EventRun> Runs { get; init; } = [];
}
