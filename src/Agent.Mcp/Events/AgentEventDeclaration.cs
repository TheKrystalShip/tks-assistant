using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.AI;

using ModelContextProtocol;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>The delivery modes an event type offers; the harness never subscribes by webhook.</summary>
[Flags]
public enum EventDelivery
{
    /// <summary>The client polls <c>events/poll</c> with its cursor.</summary>
    Poll = 1,

    /// <summary>The client holds an <c>events/stream</c> request open.</summary>
    Push = 2,
}

/// <summary>
/// An event type a product offers, declared in code beside its tools: its name, what it tells a person, the subscription's
/// arguments and an occurrence's payload as records the product's JSON context registers, and who may subscribe. The
/// product publishes occurrences to <see cref="AgentEventHub"/>.
/// </summary>
/// <typeparam name="TArgs">The subscription's arguments: filters over the occurrences. Every member is optional to the person.</typeparam>
/// <typeparam name="TPayload">What an occurrence carries: enough to tell what happened, and no more.</typeparam>
public sealed class AgentEventDeclaration<TArgs, TPayload>
    where TArgs : class
    where TPayload : class
{
    /// <summary>The event type's name, a dotted lowercase word such as <c>recipe.added</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What happens, in a sentence the model reads to choose the event type.</summary>
    public required string Description { get; init; }

    /// <summary>What a person reads a wake of this type as: <c>Recipe added</c>. The name when absent.</summary>
    public string? Title { get; init; }

    /// <summary>The delivery modes offered.</summary>
    public EventDelivery Delivery { get; init; } = EventDelivery.Poll | EventDelivery.Push;

    /// <summary>
    /// Whether the person may subscribe with these arguments. It is asked at the first poll or stream, and again at every poll
    /// and every delivery, so a person who loses what lets them subscribe stops receiving. Absent permits every person.
    /// </summary>
    public Func<SessionPerson, TArgs, bool>? Permitted { get; init; }

    /// <summary>
    /// Whether an occurrence belongs to a subscription's arguments, for this person. Absent matches every occurrence.
    /// </summary>
    public Func<SessionPerson, TArgs, TPayload, bool>? Matches { get; init; }
}

/// <summary>An event type as the server holds it: the declaration with its descriptor and the product's JSON.</summary>
internal abstract class AgentEventType
{
    public required string Name { get; init; }

    public required EventDelivery Delivery { get; init; }

    public required EventDescriptor Descriptor { get; init; }

    /// <summary>The subscription's arguments; a refusal names what is wrong with them.</summary>
    public abstract object ParseArguments(JsonElement? arguments);

    public abstract bool Permits(SessionPerson person, object arguments);

    public abstract bool Matches(SessionPerson person, object arguments, object payload);

    /// <summary>The payload as an occurrence carries it.</summary>
    public abstract JsonElement Pack(object payload);

    public abstract Type PayloadType { get; }

    /// <summary>Whether the type's occurrences are read by the product on each poll, as the person, rather than published to the hub.</summary>
    public virtual bool Polled => false;

    /// <summary>Reads a polled type's occurrences as <paramref name="person"/>.</summary>
    public virtual ValueTask<PolledResult> PollAsync(
        SessionPerson person, string bearer, object arguments, EventPollRequest read, int max, IServiceProvider services,
        TimeProvider time, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"The event type {Name} is published to the hub; it is not polled upstream.");
}

internal sealed class AgentEventType<TArgs, TPayload> : AgentEventType
    where TArgs : class
    where TPayload : class
{
    private readonly JsonTypeInfo<TArgs> _arguments;
    private readonly JsonTypeInfo<TPayload> _payload;
    private readonly Func<SessionPerson, TArgs, bool>? _permitted;
    private readonly Func<SessionPerson, TArgs, TPayload, bool>? _matches;

    private AgentEventType(AgentJson json, AgentEventDeclaration<TArgs, TPayload> declaration)
    {
        _arguments = json.Of<TArgs>();
        _payload = json.Of<TPayload>();
        _permitted = declaration.Permitted;
        _matches = declaration.Matches;
    }

    public override Type PayloadType => typeof(TPayload);

    public static AgentEventType Create(AgentJson json, AgentEventDeclaration<TArgs, TPayload> declaration)
    {
        if (!declaration.Delivery.HasFlag(EventDelivery.Poll) && !declaration.Delivery.HasFlag(EventDelivery.Push))
            throw new InvalidOperationException($"The event type {declaration.Name} offers no delivery mode.");

        var modes = new List<string>();
        if (declaration.Delivery.HasFlag(EventDelivery.Poll))
            modes.Add(EventProtocol.PollMode);
        if (declaration.Delivery.HasFlag(EventDelivery.Push))
            modes.Add(EventProtocol.PushMode);

        var title = string.IsNullOrWhiteSpace(declaration.Title) ? declaration.Name : declaration.Title.Trim();
        return new AgentEventType<TArgs, TPayload>(json, declaration)
        {
            Name = declaration.Name,
            Delivery = declaration.Delivery,
            Descriptor = new EventDescriptor
            {
                Name = declaration.Name,
                Description = declaration.Description,
                Delivery = [.. modes],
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

    public override bool Permits(SessionPerson person, object arguments) => _permitted?.Invoke(person, (TArgs)arguments) ?? true;

    public override bool Matches(SessionPerson person, object arguments, object payload) =>
        _matches?.Invoke(person, (TArgs)arguments, (TPayload)payload) ?? true;

    public override JsonElement Pack(object payload) => JsonSerializer.SerializeToElement((TPayload)payload, _payload);
}

/// <summary>The errors of the events methods, as the extension names them.</summary>
internal static class EventRefusal
{
    public static McpProtocolException InvalidParams(string message) => new(message, McpErrorCode.InvalidParams);

    public static McpProtocolException NotFound(string name) =>
        new($"There is no event type {name}.", (McpErrorCode)EventProtocol.NotFound);

    public static McpProtocolException Forbidden(string name) =>
        new($"The person may not subscribe to {name} with these arguments.", (McpErrorCode)EventProtocol.Forbidden);

    public static McpProtocolException Unsupported(string name, string mode) =>
        new($"The event type {name} is not delivered by {mode}.", (McpErrorCode)EventProtocol.Unsupported);
}
