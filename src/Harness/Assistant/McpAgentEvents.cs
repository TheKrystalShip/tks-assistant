using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Events;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Polls an agent's event types on its MCP server as the person, with the headers of a call nobody watches,
/// as a tool call is made. The SDK has no support for the Events extension, so the requests are raw ones on the
/// connection's client.
/// </summary>
internal sealed class McpAgentEvents(
    IOptions<AssistantOptions> options, AgentHeaders headers, AgentLinks links, ILogger<McpAgentEvents> logger) : IAgentEvents
{
    public bool Serves(string agent) =>
        options.Value.Agents.TryGetValue(agent, out var configured) && configured.HasServer;

    public async Task<AgentEventPoll> PollAsync(AgentEventAsk ask, CancellationToken cancellationToken)
    {
        try
        {
            var sent = await HeadersAsync(ask, cancellationToken);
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
                new CallScope(sent),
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
            var (failure, reason, refusal) = FailureOf(ex);
            if (failure == AgentEventFailure.Unavailable)
                logger.LogWarning("Could not poll {Event} of {Agent}: {Reason}", ask.Event, ask.Agent, reason);
            return new AgentEventPoll { Failure = failure, Reason = reason, Refusal = refusal };
        }
    }

    // Nobody is present as a monitor looks.
    private Task<IReadOnlyDictionary<string, string>> HeadersAsync(AgentEventAsk ask, CancellationToken cancellationToken) =>
        headers.ForPersonAsync(ask.Agent, ask.Subject, attended: false, cancellationToken);

    private static JsonRpcRequest Routed(string method, string name, JsonNode? parameters)
    {
#pragma warning disable MCPEXP002 // the routing name is how the SDK sets Mcp-Name
        return new JsonRpcRequest { Method = method, Params = parameters, Context = new JsonRpcMessageContext { RoutingName = name } };
#pragma warning restore MCPEXP002
    }

    private static AgentEventOccurrence Occurrence(EventOccurrence e) => new(e.EventId, e.Name, e.Timestamp, e.Data.Clone(), e.Cursor);

    private static (AgentEventFailure Failure, string Reason, AgentRefusal? Refusal) FailureOf(Exception ex)
    {
        switch (ex)
        {
            case AgentRefusedException { Refusal.Lasting: true } refused:
                return (AgentEventFailure.Held, refused.Refusal.Notice, refused.Refusal);
            case AgentRefusedException refused:
                return (AgentEventFailure.Unavailable, refused.Refusal.Notice, null);
            case McpProtocolException protocol:
                return ((int)protocol.ErrorCode switch
                {
                    EventProtocol.Forbidden => AgentEventFailure.Forbidden,
                    EventProtocol.NotFound or EventProtocol.Unsupported or (int)McpErrorCode.InvalidParams => AgentEventFailure.Gone,
                    _ => AgentEventFailure.Unavailable,
                }, protocol.Message, null);
            default:
                return (AgentEventFailure.Unavailable, ex.Message, null);
        }
    }
}
