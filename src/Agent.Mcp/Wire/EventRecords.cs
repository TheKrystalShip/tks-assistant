using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp;

// The shapes of the MCP Events extension (io.modelcontextprotocol/events): what a server lists, polls and streams, and what the
// harness's client reads back. Code where MCP runs may hold a payload as a JsonElement, which these do.

/// <summary>The extension's names: its identifier, methods, notifications and error codes.</summary>
public static class EventProtocol
{
    /// <summary>The extension's identifier, a key of the capabilities a server advertises.</summary>
    public const string Extension = "io.modelcontextprotocol/events";

    public const string List = "events/list";
    public const string Poll = "events/poll";
    public const string Stream = "events/stream";

    public const string NotifyActive = "notifications/events/active";
    public const string NotifyEvent = "notifications/events/event";
    public const string NotifyHeartbeat = "notifications/events/heartbeat";
    public const string NotifyTerminated = "notifications/events/terminated";

    /// <summary>The key of a stream's <c>_meta</c> naming the <c>events/stream</c> request it belongs to.</summary>
    public const string SubscriptionId = "io.modelcontextprotocol/subscriptionId";

    /// <summary>The delivery mode names of an event type.</summary>
    public const string PollMode = "poll";

    public const string PushMode = "push";

    public const string Complete = "complete";

    // The error codes the extension defines; the standard InvalidParams is -32602.
    public const int NotFound = -32023;
    public const int Forbidden = -32024;
    public const int ResourceExhausted = -32025;
    public const int Unsupported = -32026;
}

/// <summary>An event type as <c>events/list</c> describes it.</summary>
public sealed record EventDescriptor
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>The delivery modes it supports: <c>poll</c> and <c>push</c>.</summary>
    public string[] Delivery { get; set; } = [];

    /// <summary>A JSON Schema of the subscription's arguments.</summary>
    public JsonElement InputSchema { get; set; }

    /// <summary>A JSON Schema of an occurrence's <c>data</c>.</summary>
    public JsonElement PayloadSchema { get; set; }

    /// <summary>The event type's <c>_meta</c>: its title under <c>com.thekrystalship/event</c>.</summary>
    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}

/// <summary>What a person reads of an event type besides its name: the title a wake is shown under.</summary>
public sealed record EventMeta
{
    public string Title { get; set; } = "";
}

/// <summary>The result of <c>events/list</c>.</summary>
public sealed record EventsListResult
{
    public string ResultType { get; set; } = EventProtocol.Complete;

    public EventDescriptor[] Events { get; set; } = [];
}

/// <summary>The params of <c>events/poll</c> and, with <see cref="EventStreamRequest.HeartbeatMs"/>, of <c>events/stream</c>.</summary>
public record EventPollRequest
{
    public string Name { get; set; } = "";

    public JsonElement? Arguments { get; set; }

    /// <summary>Where the subscription stands; absent starts from now.</summary>
    public string? Cursor { get; set; }

    /// <summary>Events older than this are not replayed.</summary>
    public long? MaxAgeMs { get; set; }

    public int? MaxEvents { get; set; }
}

/// <summary>The params of <c>events/stream</c>.</summary>
public sealed record EventStreamRequest : EventPollRequest
{
    public long? HeartbeatMs { get; set; }
}

/// <summary>One event that occurred, as a poll returns it and a stream delivers it.</summary>
public sealed record EventOccurrence
{
    /// <summary>Stable across polls and streams; the dedupe key within a subscription.</summary>
    public string EventId { get; set; } = "";

    public string Name { get; set; } = "";

    public DateTimeOffset Timestamp { get; set; }

    public JsonElement Data { get; set; }

    /// <summary>The subscription's position after this event; pushes only.</summary>
    public string? Cursor { get; set; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}

/// <summary>The result of <c>events/poll</c>.</summary>
public sealed record EventPollResult
{
    public string ResultType { get; set; } = EventProtocol.Complete;

    public EventOccurrence[] Events { get; set; } = [];

    public string? Cursor { get; set; }

    /// <summary>The server started from a later position than the cursor named: events may have been skipped.</summary>
    public bool Truncated { get; set; }

    public bool HasMore { get; set; }

    public long NextPollMs { get; set; }
}

/// <summary><c>notifications/events/active</c>: the stream is confirmed, or a gap was crossed.</summary>
public sealed record EventActive
{
    public string? Cursor { get; set; }

    public bool Truncated { get; set; }

    public long HeartbeatMs { get; set; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}

/// <summary><c>notifications/events/heartbeat</c>: the position the server has checked up to.</summary>
public sealed record EventHeartbeat
{
    public string? Cursor { get; set; }

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}

/// <summary>The error of <c>notifications/events/terminated</c>.</summary>
public sealed record EventError
{
    public int Code { get; set; }

    public string Message { get; set; } = "";
}

/// <summary><c>notifications/events/terminated</c>: the subscription ended; the stream closes after it.</summary>
public sealed record EventTerminated
{
    public EventError Error { get; set; } = new();

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}

/// <summary>The final result of <c>events/stream</c>.</summary>
public sealed record EventStreamResult
{
    public string ResultType { get; set; } = EventProtocol.Complete;

    [JsonPropertyName("_meta")]
    public JsonObject? Meta { get; set; }
}
