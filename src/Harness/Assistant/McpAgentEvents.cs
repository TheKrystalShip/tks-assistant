using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Events;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Polls and streams an agent's event types on its MCP server as the person, with the product token their grant is traded
/// for, as a tool call is made. The SDK has no support for the Events extension, so the requests are raw ones on the
/// connection's client; a stream's notifications are those of the extension, told apart by the stream's request id.
/// </summary>
internal sealed class McpAgentEvents(
    IOptions<AssistantOptions> options, GrantBook grants, AgentLinks links, ILogger<McpAgentEvents> logger) : IAgentEvents
{
    public bool Serves(string agent) =>
        options.Value.Agents.TryGetValue(agent, out var configured) && !string.IsNullOrWhiteSpace(configured.Url);

    public async Task<AgentEventPoll> PollAsync(AgentEventAsk ask, CancellationToken cancellationToken)
    {
        try
        {
            var token = await TokenAsync(ask, cancellationToken);
            var link = await links.LinkAsync(ask.Agent, cancellationToken);
            var request = new EventPollRequest
            {
                Name = ask.Event,
                Arguments = ask.Arguments,
                Cursor = ask.Cursor,
                MaxEvents = ask.MaxEvents,
                MaxAgeMs = ask.MaxAge is { } age ? (long)age.TotalMilliseconds : null,
            };
            var answer = await link.RunAsync(
                new CallScope(token),
                client => client.SendRequestAsync(
                    Routed(EventProtocol.Poll, ask.Event, JsonSerializer.SerializeToNode(request, AgentMcpJsonContext.Default.EventPollRequest)),
                    cancellationToken));
            var poll = JsonSerializer.Deserialize(answer.Result, AgentMcpJsonContext.Default.EventPollResult)
                ?? throw new JsonException("The poll's result is empty.");
            return new AgentEventPoll
            {
                Events = [.. poll.Events.Select(Occurrence)],
                Cursor = poll.Cursor,
                Truncated = poll.Truncated,
                HasMore = poll.HasMore,
                Next = poll.NextPollMs > 0 ? TimeSpan.FromMilliseconds(poll.NextPollMs) : null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (failure, reason) = FailureOf(ex);
            if (failure == AgentEventFailure.Unavailable)
                logger.LogWarning("Could not poll {Event} of {Agent}: {Reason}", ask.Event, ask.Agent, reason);
            return new AgentEventPoll { Failure = failure, Reason = reason };
        }
    }

    public async Task<AgentEventFailure> StreamAsync(AgentEventAsk ask, Func<AgentEventFrame, Task> onFrame, CancellationToken cancellationToken)
    {
        var id = "stream-" + Guid.NewGuid().ToString("N");
        try
        {
            var token = await TokenAsync(ask, cancellationToken);
            var link = await links.LinkAsync(ask.Agent, cancellationToken);
            var ended = AgentEventFailure.None;
            var request = new EventStreamRequest
            {
                Name = ask.Event,
                Arguments = ask.Arguments,
                Cursor = ask.Cursor,
                MaxAgeMs = ask.MaxAge is { } age ? (long)age.TotalMilliseconds : null,
            };
            var routed = Routed(EventProtocol.Stream, ask.Event, JsonSerializer.SerializeToNode(request, AgentMcpJsonContext.Default.EventStreamRequest));
            routed.Id = new RequestId(id);

            await link.RunAsync(new CallScope(token), async client =>
            {
                await using var active = client.RegisterNotificationHandler(EventProtocol.NotifyActive, (n, _) => Take(id, n, AgentMcpJsonContext.Default.EventActive,
                    a => onFrame(new AgentEventFrame { Cursor = a.Cursor, Truncated = a.Truncated })));
                await using var occurred = client.RegisterNotificationHandler(EventProtocol.NotifyEvent, (n, _) => Take(id, n, AgentMcpJsonContext.Default.EventOccurrence,
                    e => onFrame(new AgentEventFrame { Occurrence = Occurrence(e), Cursor = e.Cursor })));
                await using var beat = client.RegisterNotificationHandler(EventProtocol.NotifyHeartbeat, (n, _) => Take(id, n, AgentMcpJsonContext.Default.EventHeartbeat,
                    h => onFrame(new AgentEventFrame { Cursor = h.Cursor })));
                await using var terminated = client.RegisterNotificationHandler(EventProtocol.NotifyTerminated, (n, _) => Take(id, n, AgentMcpJsonContext.Default.EventTerminated, t =>
                {
                    ended = t.Error.Code == EventProtocol.NotFound ? AgentEventFailure.Gone : AgentEventFailure.Forbidden;
                    return Task.CompletedTask;
                }));
                return await client.SendRequestAsync(routed, cancellationToken);
            });
            return ended;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (failure, reason) = FailureOf(ex);
            logger.LogWarning("The stream of {Event} of {Agent} ended: {Reason}", ask.Event, ask.Agent, reason);
            return failure;
        }
    }

    private async Task<string> TokenAsync(AgentEventAsk ask, CancellationToken cancellationToken) =>
        await grants.ProductTokenAsync(ask.Subject, options.Value.Agents[ask.Agent].Audience, cancellationToken);

    private static JsonRpcRequest Routed(string method, string name, JsonNode? parameters)
    {
#pragma warning disable MCPEXP002 // the routing name is how the SDK sets Mcp-Name
        return new JsonRpcRequest { Method = method, Params = parameters, Context = new JsonRpcMessageContext { RoutingName = name } };
#pragma warning restore MCPEXP002
    }

    // A frame of the stream named by id; one of another stream sharing the connection is not ours.
    private static async ValueTask Take<T>(
        string id, JsonRpcNotification notification, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, Func<T, Task> handle)
        where T : class
    {
        if (notification.Params?["_meta"]?[EventProtocol.SubscriptionId]?.ToString() == id
            && notification.Params.Deserialize(info) is { } frame)
            await handle(frame);
    }

    private static AgentEventOccurrence Occurrence(EventOccurrence e) => new(e.EventId, e.Name, e.Timestamp, e.Data.Clone(), e.Cursor);

    private static (AgentEventFailure Failure, string Reason) FailureOf(Exception ex)
    {
        switch (ex)
        {
            case AuthException { Failure: AuthFailure.GrantEnded } auth:
                return (AgentEventFailure.GrantEnded, auth.Message);
            case AuthException { Failure: AuthFailure.NotEntitled } auth:
                return (AgentEventFailure.NotEntitled, auth.Message);
            case AuthException auth:
                return (AgentEventFailure.Unavailable, auth.Message);
            case McpProtocolException protocol:
                return ((int)protocol.ErrorCode switch
                {
                    EventProtocol.Forbidden => AgentEventFailure.Forbidden,
                    EventProtocol.NotFound or EventProtocol.Unsupported or (int)McpErrorCode.InvalidParams => AgentEventFailure.Gone,
                    _ => AgentEventFailure.Unavailable,
                }, protocol.Message);
            default:
                return (AgentEventFailure.Unavailable, ex.Message);
        }
    }
}
