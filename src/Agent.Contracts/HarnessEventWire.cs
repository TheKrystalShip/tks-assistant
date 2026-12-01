using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

// Event subscriptions, after the schedules beside them: the model makes, lists and removes them with event_subscribe,
// event_list and event_remove, and each one asks the person. A subscription is the person's: the harness polls or streams the
// agent's MCP server as them, and an occurrence wakes the conversation the subscription was made in, or opens a new unattended
// conversation of the agent. docs/harness-protocol.md is the prose.

/// <summary>A subscription to an agent's event type, as a surface shows it.</summary>
public sealed record EventSubscriptionInfo
{
    public string Id { get; set; } = "";

    /// <summary>The conversation an occurrence wakes; absent when each occurrence opens a conversation of its own.</summary>
    public string? ConversationId { get; set; }

    /// <summary>The event type's name at the agent's server: <c>instance.stopped</c>.</summary>
    public string Event { get; set; } = "";

    /// <summary>The event type's title, which an occurrence's wake is shown under: <c>Instance stopped</c>.</summary>
    public string EventTitle { get; set; } = "";

    /// <summary>A short name the person reads: <c>Terraria stops</c>.</summary>
    public string Title { get; set; } = "";

    /// <summary>What the person asked to hear about, in words: the subscription's arguments.</summary>
    public string Filter { get; set; } = "";

    /// <summary>The arguments the event type was subscribed with.</summary>
    public JsonElement Arguments { get; set; }

    /// <summary><c>poll</c> or <c>push</c>.</summary>
    public string Delivery { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it was removed; absent while it stands.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary><c>person</c>, <c>assistant</c> or <c>server</c> (the agent's server ended it); absent while it stands.</summary>
    public string? RemovedBy { get; set; }

    /// <summary>
    /// Why nothing is delivered now: the person's grant has ended and the subscription goes on when they sign in again.
    /// Absent while it delivers.
    /// </summary>
    public string? Suspended { get; set; }

    /// <summary>What came of the latest occurrences, oldest first; at most twenty.</summary>
    public IReadOnlyList<EventRunInfo> Runs { get; set; } = [];
}

/// <summary>What came of one occurrence, or of a gap in what the server held.</summary>
public sealed record EventRunInfo
{
    public DateTimeOffset At { get; set; }

    /// <summary>The occurrence's id at the server; absent on a gap.</summary>
    public string? EventId { get; set; }

    /// <summary>
    /// <c>woke</c> (its conversation's inbox took it), <c>opened</c> (a conversation of its own was opened for it),
    /// <c>truncated</c> (the server skipped events before it started delivering again), or <c>failed</c>.
    /// </summary>
    public string Outcome { get; set; } = "";

    /// <summary>What a person reads of it.</summary>
    public string? Detail { get; set; }
}

/// <summary>The outcomes of <see cref="EventRunInfo.Outcome"/>.</summary>
public static class EventOutcomes
{
    public const string Woke = "woke";
    public const string Opened = "opened";
    public const string Truncated = "truncated";
    public const string Failed = "failed";

    /// <summary>Nothing is delivered because the person's grant has ended or they no longer hold the product.</summary>
    public const string Suspended = "suspended";
}

/// <summary>The answer of <c>GET /people/{subject}/event-subscriptions</c> and <c>GET /people/{subject}/conversations/{id}/event-subscriptions</c>.</summary>
public sealed record EventSubscriptionList
{
    public IReadOnlyList<EventSubscriptionInfo> Subscriptions { get; set; } = [];
}

/// <summary><c>events.updated</c> — on a person's event stream: a subscription was made, removed, suspended, or an occurrence came.</summary>
public sealed record EventsUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.EventsUpdated;

    /// <summary>The conversation the subscription belongs to; absent for one with no conversation of its own.</summary>
    public string? ConversationId { get; set; }

    /// <summary>
    /// The subscriptions of that conversation as they now stand, removed ones included; for one with no conversation,
    /// the person's standing subscriptions of that kind.
    /// </summary>
    public IReadOnlyList<EventSubscriptionInfo> Subscriptions { get; set; } = [];
}

/// <summary>An event type an agent offers, as its profile carries it for the model's <c>event_subscribe</c>.</summary>
public sealed record ProfileEvent
{
    public string Name { get; set; } = "";

    public string Title { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary><c>poll</c> and <c>push</c>.</summary>
    public IReadOnlyList<string> Delivery { get; set; } = [];

    /// <summary>A JSON Schema of the subscription's arguments.</summary>
    public JsonElement InputSchema { get; set; }
}
