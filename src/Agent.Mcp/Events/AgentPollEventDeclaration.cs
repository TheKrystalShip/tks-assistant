using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.AI;

using ModelContextProtocol;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// An event type the product reads from its upstream when a person polls, as that person, rather than publishing to
/// <see cref="AgentEventHub"/>. It is poll-only: <c>events/stream</c> refuses it as an unsupported mode. Use it when the
/// occurrences live in a system that only the person's own credential may read.
/// </summary>
/// <typeparam name="TArgs">The subscription's arguments. Every member is optional to the person.</typeparam>
/// <typeparam name="TPayload">What an occurrence carries: enough to tell what happened, and no more.</typeparam>
public sealed class AgentPollEventDeclaration<TArgs, TPayload>
    where TArgs : class
    where TPayload : class
{
    /// <summary>The event type's name, a dotted lowercase word such as <c>reactor.decision</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What happens, in a sentence the model reads to choose the event type.</summary>
    public required string Description { get; init; }

    /// <summary>What a person reads a wake of this type as. The name when absent.</summary>
    public string? Title { get; init; }

    /// <summary>Whether the person may subscribe with these arguments; asked at every poll. Absent permits every person.</summary>
    public Func<SessionPerson, TArgs, bool>? Permitted { get; init; }

    /// <summary>
    /// Reads what happened since the poll's cursor, as the polling person. It owns its cursor: a null cursor starts from now
    /// and answers the cursor of that moment with no events, and a cursor it cannot read is answered from a position it
    /// chooses with <see cref="EventPollOutcome{TPayload}.Truncated"/> set. It honours <see cref="EventPollContext{TArgs}.MaxEvents"/>
    /// and says <see cref="EventPollOutcome{TPayload}.HasMore"/> when more waits. A person the upstream refuses gets no
    /// occurrences: the function answers an empty outcome with the cursor it was given.
    /// </summary>
    public required Func<EventPollContext<TArgs>, ValueTask<EventPollOutcome<TPayload>>> Poll { get; init; }
}

/// <summary>What a poll function is given.</summary>
/// <param name="Person">The person polling.</param>
/// <param name="Bearer">The bearer token the poll arrived with, which the upstream accepts as the person's.</param>
/// <param name="Arguments">The subscription's arguments.</param>
/// <param name="Cursor">Where the subscription stands, as the function last answered it; null starts from now.</param>
/// <param name="MaxEvents">The most occurrences this poll may return.</param>
/// <param name="MaxAgeMs">Occurrences older than this are not wanted; null when the client gave none.</param>
/// <param name="Services">The server's services for the request.</param>
/// <param name="CancellationToken">Cancelled when the request is.</param>
public sealed record EventPollContext<TArgs>(
    SessionPerson Person, string Bearer, TArgs Arguments, string? Cursor, int MaxEvents, long? MaxAgeMs,
    IServiceProvider Services, CancellationToken CancellationToken)
    where TArgs : class;

/// <summary>What a poll function answers.</summary>
/// <param name="Events">The occurrences after the cursor, oldest first, at most the context's <c>MaxEvents</c>.</param>
/// <param name="Cursor">The subscription's position after them.</param>
/// <param name="Truncated">The function started from a later position than the cursor named: occurrences may have been skipped.</param>
/// <param name="HasMore">More occurrences wait behind <paramref name="Cursor"/>.</param>
public sealed record EventPollOutcome<TPayload>(
    IReadOnlyList<PolledEvent<TPayload>> Events, string Cursor, bool Truncated = false, bool HasMore = false)
    where TPayload : class;

/// <summary>One occurrence a poll function found.</summary>
/// <param name="EventId">The occurrence's stable id, the same on every poll that returns it.</param>
/// <param name="Payload">What it carries.</param>
/// <param name="Timestamp">When it happened; the poll's time when absent.</param>
public sealed record PolledEvent<TPayload>(string EventId, TPayload Payload, DateTimeOffset? Timestamp = null)
    where TPayload : class;

/// <summary>One poll's answer with its payloads already packed.</summary>
internal sealed record PolledResult(IReadOnlyList<EventOccurrence> Events, string Cursor, bool Truncated, bool HasMore);

/// <summary>An event type whose occurrences a poll reads from the product's upstream.</summary>
internal sealed class AgentPolledEventType<TArgs, TPayload> : AgentEventType
    where TArgs : class
    where TPayload : class
{
    private readonly JsonTypeInfo<TArgs> _arguments;
    private readonly JsonTypeInfo<TPayload> _payload;
    private readonly AgentPollEventDeclaration<TArgs, TPayload> _declaration;

    private AgentPolledEventType(AgentJson json, AgentPollEventDeclaration<TArgs, TPayload> declaration)
    {
        _arguments = json.Of<TArgs>();
        _payload = json.Of<TPayload>();
        _declaration = declaration;
    }

    public override Type PayloadType => typeof(TPayload);

    public override bool Polled => true;

    public static AgentEventType Create(AgentJson json, AgentPollEventDeclaration<TArgs, TPayload> declaration)
    {
        var title = string.IsNullOrWhiteSpace(declaration.Title) ? declaration.Name : declaration.Title.Trim();
        return new AgentPolledEventType<TArgs, TPayload>(json, declaration)
        {
            Name = declaration.Name,
            Delivery = EventDelivery.Poll,
            Descriptor = new EventDescriptor
            {
                Name = declaration.Name,
                Description = declaration.Description,
                Delivery = [EventProtocol.PollMode],
                InputSchema = AIJsonUtilities.CreateJsonSchema(typeof(TArgs), serializerOptions: json.Options),
                PayloadSchema = AIJsonUtilities.CreateJsonSchema(typeof(TPayload), serializerOptions: json.Options),
                Meta = new JsonObject
                {
                    [McpKeys.Event] = JsonSerializer.SerializeToNode(new EventMeta { Title = title }, AgentMcpJsonContext.Default.EventMeta),
                },
            },
        };
    }

    public override object ParseArguments(JsonElement? arguments)
    {
        try
        {
            return arguments is { ValueKind: JsonValueKind.Object } given
                ? JsonSerializer.Deserialize(given, _arguments) ?? throw new JsonException("The arguments are empty.")
                : JsonSerializer.Deserialize("{}", _arguments)!;
        }
        catch (JsonException ex)
        {
            throw EventRefusal.InvalidParams($"The arguments of {Name} could not be read: {ex.Message}");
        }
    }

    public override bool Permits(SessionPerson person, object arguments) => _declaration.Permitted?.Invoke(person, (TArgs)arguments) ?? true;

    public override bool Matches(SessionPerson person, object arguments, object payload) => true;

    public override JsonElement Pack(object payload) => JsonSerializer.SerializeToElement((TPayload)payload, _payload);

    public override async ValueTask<PolledResult> PollAsync(
        SessionPerson person, string bearer, object arguments, EventPollRequest read, int max, IServiceProvider services,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var outcome = await _declaration.Poll(new EventPollContext<TArgs>(
            person, bearer, (TArgs)arguments, read.Cursor, max, read.MaxAgeMs, services, cancellationToken));
        var now = time.GetUtcNow();
        var events = outcome.Events.Take(max).Select(e => new EventOccurrence
        {
            EventId = e.EventId,
            Name = Name,
            Timestamp = e.Timestamp ?? now,
            Data = JsonSerializer.SerializeToElement(e.Payload, _payload),
        }).ToList();
        return new PolledResult(events, outcome.Cursor, outcome.Truncated, outcome.HasMore || outcome.Events.Count > max);
    }
}
