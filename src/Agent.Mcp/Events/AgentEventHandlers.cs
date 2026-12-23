#pragma warning disable MCPEXP002 // custom request handlers are experimental
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// The server's answers to <c>events/list</c>, <c>events/poll</c> and <c>events/stream</c>, on the SDK's raw request handlers
/// (the SDK has no Events support of its own). A person's token subscribes; the assistant's own token lists the types, as it
/// reads the rest of the definition. A subscription's permission is checked when it starts and again at every poll, every
/// delivery and every heartbeat; a stream ends when the person's token expires, and the client reconnects with a fresh one and
/// its cursor.
/// </summary>
internal static class AgentEventHandlers
{
    private const int DefaultMaxEvents = 50;
    private const int MostEvents = 500;
    private static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestStream = TimeSpan.FromDays(1);
    private static readonly TimeSpan LeastHeartbeat = TimeSpan.FromSeconds(1);

    public static IEnumerable<McpServerRequestHandler> For(AgentMcpRuntime runtime)
    {
        yield return new McpServerRequestHandler { Method = EventProtocol.List, Handler = (request, _) => List(runtime) };
        yield return new McpServerRequestHandler { Method = EventProtocol.Poll, RoutingNameParameter = "name", Handler = (request, ct) => Poll(runtime, request, ct) };
        yield return new McpServerRequestHandler { Method = EventProtocol.Stream, RoutingNameParameter = "name", Handler = (request, ct) => StreamAsync(runtime, request, ct) };
    }

    private static ValueTask<JsonNode?> List(AgentMcpRuntime runtime) =>
        ValueTask.FromResult<JsonNode?>(JsonSerializer.SerializeToNode(
            new EventsListResult { Events = [.. runtime.Events.Select(e => e.Descriptor)] }, AgentMcpJsonContext.Default.EventsListResult));

    private static async ValueTask<JsonNode?> Poll(AgentMcpRuntime runtime, RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var (person, hub, type, arguments, read) = Open(runtime, request, EventDelivery.Poll);
        var max = Math.Clamp(read.MaxEvents ?? DefaultMaxEvents, 1, MostEvents);
        EventPollResult result;
        if (type.Polled)
        {
            var polled = await type.PollAsync(
                person, BearerOf(request), arguments, read, max, request.Services!, runtime.Time, cancellationToken);
            result = new EventPollResult
            {
                Events = [.. polled.Events],
                Cursor = polled.Cursor,
                Truncated = polled.Truncated,
                HasMore = polled.HasMore,
                NextPollMs = (long)runtime.Options.EventPollInterval.TotalMilliseconds,
            };
        }
        else
        {
            var batch = hub.Read(
                type.Name, read.Cursor, read.MaxAgeMs, max,
                held => type.Permits(person, arguments) && type.Matches(person, arguments, held.Payload));
            result = new EventPollResult
            {
                Events = [.. batch.Events.Select(e => Occurrence(type, e, null))],
                Cursor = batch.Cursor,
                Truncated = batch.Truncated,
                HasMore = batch.HasMore,
                NextPollMs = (long)runtime.Options.EventPollInterval.TotalMilliseconds,
            };
        }

        return JsonSerializer.SerializeToNode(result, AgentMcpJsonContext.Default.EventPollResult);
    }

    // The bearer token the request arrived with: what the product's upstream accepts as the person's own.
    private static string BearerOf(RequestContext<JsonNode?> request)
    {
        const string scheme = "Bearer ";
        var header = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.Request.Headers.Authorization.ToString() ?? "";
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            throw new McpProtocolException("Events are subscribed to with a person's token.", McpErrorCode.InvalidRequest);
        return header[scheme.Length..].Trim();
    }

    private static async ValueTask<JsonNode?> StreamAsync(AgentMcpRuntime runtime, RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var (person, hub, type, arguments, read) = Open(runtime, request, EventDelivery.Push);
        var subscription = SubscriptionId(request);
        var heartbeat = TimeSpan.FromMilliseconds(Math.Max(
            LeastHeartbeat.TotalMilliseconds,
            JsonSerializer.Deserialize(request.Params!, AgentMcpJsonContext.Default.EventStreamRequest)?.HeartbeatMs ?? DefaultHeartbeat.TotalMilliseconds));
        var time = runtime.Time;

        // The stream lasts as long as the person's token does, and never past a day.
        var left = Min(person.ExpiresAt - time.GetUtcNow(), LongestStream);
        using var expiry = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, time);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);

        var first = hub.Read(type.Name, read.Cursor, read.MaxAgeMs, MostEvents, held => Wanted(held));
        var cursor = first.Cursor;
        var confirmed = false;
        try
        {
            // Everything the replay holds, then what comes.
            var next = first;
            while (true)
            {
                // The token's end is seen between messages, never within one: a message cut in the middle takes the stream's own
                // answer with it.
                lifetime.Token.ThrowIfCancellationRequested();
                if (!confirmed)
                {
                    await Send(request, EventProtocol.NotifyActive, JsonSerializer.SerializeToNode(
                        new EventActive { Cursor = cursor, Truncated = next.Truncated, HeartbeatMs = (long)heartbeat.TotalMilliseconds, Meta = Meta(subscription) },
                        AgentMcpJsonContext.Default.EventActive), cancellationToken);
                    confirmed = true;
                }

                foreach (var held in next.Events)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (!type.Permits(person, arguments))
                    {
                        await Terminate(request, subscription, cancellationToken);
                        return Done(subscription);
                    }

                    await Send(request, EventProtocol.NotifyEvent, JsonSerializer.SerializeToNode(
                        Occurrence(type, held, hub.CursorOf(held)) with { Meta = Meta(subscription) }, AgentMcpJsonContext.Default.EventOccurrence), cancellationToken);
                }

                cursor = next.Cursor;
                if (next.HasMore)
                {
                    next = hub.Read(type.Name, cursor, null, MostEvents, held => Wanted(held));
                    continue;
                }

                // Wait for the next occurrence, or send the heartbeat, which also asks again whether the person may still listen.
                using var round = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var arrived = hub.NextAsync(type.Name, cursor, round.Token);
                var beat = Task.Delay(heartbeat, time, round.Token);
                var done = await Task.WhenAny(arrived, beat);
                await round.CancelAsync();
                if (done == beat)
                {
                    if (!type.Permits(person, arguments))
                    {
                        await Terminate(request, subscription, cancellationToken);
                        return Done(subscription);
                    }

                    // The cursor advances past occurrences this subscription does not want.
                    next = hub.Read(type.Name, cursor, null, MostEvents, held => Wanted(held));
                    cursor = next.Cursor;
                    await Send(request, EventProtocol.NotifyHeartbeat, JsonSerializer.SerializeToNode(
                        new EventHeartbeat { Cursor = cursor, Meta = Meta(subscription) }, AgentMcpJsonContext.Default.EventHeartbeat), cancellationToken);
                }
                else
                {
                    next = hub.Read(type.Name, cursor, null, MostEvents, held => Wanted(held));
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // The client went away, or its token ran out: the stream closes and the client reconnects with its cursor.
            return Done(subscription);
        }

        bool Wanted(AgentEventHub.Held held) => type.Permits(person, arguments) && type.Matches(person, arguments, held.Payload);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    // The request's person, the event type it names, and the subscription it asks for, refused in the extension's words.
    private static (SessionPerson Person, AgentEventHub Hub, AgentEventType Type, object Arguments, EventPollRequest Read) Open(
        AgentMcpRuntime runtime, RequestContext<JsonNode?> request, EventDelivery mode)
    {
        if (runtime.Identify(request.User) is not { Kind: CallerKind.Person, Person: { } person })
            throw new McpProtocolException("Events are subscribed to with a person's token.", McpErrorCode.InvalidRequest);

        EventPollRequest? read;
        try
        {
            read = request.Params is null ? null : JsonSerializer.Deserialize(request.Params, AgentMcpJsonContext.Default.EventPollRequest);
        }
        catch (JsonException ex)
        {
            throw EventRefusal.InvalidParams($"The request could not be read: {ex.Message}");
        }

        if (read is null || string.IsNullOrWhiteSpace(read.Name))
            throw EventRefusal.InvalidParams("An events request names the event type in name.");

        var type = runtime.Events.FirstOrDefault(e => string.Equals(e.Name, read.Name, StringComparison.Ordinal))
            ?? throw EventRefusal.NotFound(read.Name);
        if (!type.Delivery.HasFlag(mode))
            throw EventRefusal.Unsupported(type.Name, mode == EventDelivery.Poll ? EventProtocol.PollMode : EventProtocol.PushMode);

        var arguments = type.ParseArguments(read.Arguments);
        if (!type.Permits(person, arguments))
            throw EventRefusal.Forbidden(type.Name);
        return (person, request.Services!.GetRequiredService<AgentEventHub>(), type, arguments, read);
    }

    private static EventOccurrence Occurrence(AgentEventType type, AgentEventHub.Held held, string? cursor) => new()
    {
        EventId = held.Id,
        Name = type.Name,
        Timestamp = held.At,
        Data = held.Data,
        Cursor = cursor,
    };

    private static JsonNode SubscriptionId(RequestContext<JsonNode?> request) =>
        request.JsonRpcRequest.Id.Id is long number ? JsonValue.Create(number) : JsonValue.Create(request.JsonRpcRequest.Id.ToString())!;

    private static JsonObject Meta(JsonNode subscription) => new() { [EventProtocol.SubscriptionId] = subscription.DeepClone() };

    private static Task Send(RequestContext<JsonNode?> request, string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        request.Server.SendMessageAsync(new JsonRpcNotification { Method = method, Params = parameters }, cancellationToken);

    private static async Task Terminate(RequestContext<JsonNode?> request, JsonNode subscription, CancellationToken cancellationToken) =>
        await Send(request, EventProtocol.NotifyTerminated, JsonSerializer.SerializeToNode(
            new EventTerminated
            {
                Error = new EventError { Code = EventProtocol.Forbidden, Message = "Forbidden" },
                Meta = Meta(subscription),
            },
            AgentMcpJsonContext.Default.EventTerminated), cancellationToken);

    private static JsonNode? Done(JsonNode subscription) =>
        JsonSerializer.SerializeToNode(new EventStreamResult { Meta = Meta(subscription) }, AgentMcpJsonContext.Default.EventStreamResult);
}
