using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>The progress a call reported, as the harness's client received it.</summary>
public sealed class ProgressLog
{
    private readonly List<ProgressNotificationValue> _reported = [];
    private readonly List<TaskCompletionSource> _waiting = [];

    /// <summary>What was reported so far, in order.</summary>
    public IReadOnlyList<ProgressNotificationValue> Reported
    {
        get { lock (_reported) return [.. _reported]; }
    }

    internal void Add(ProgressNotificationValue value)
    {
        lock (_reported)
        {
            _reported.Add(value);
            foreach (var waiter in _waiting)
                waiter.TrySetResult();
            _waiting.Clear();
        }
    }

    /// <summary>Completes once at least <paramref name="count"/> reports have arrived. A notification may reach the client after the call's result does.</summary>
    public async Task<IReadOnlyList<ProgressNotificationValue>> ReportedAsync(int count, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            TaskCompletionSource waiter;
            lock (_reported)
            {
                if (_reported.Count >= count)
                    return [.. _reported];
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add(waiter);
            }

            await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The harness's side of an agent's MCP server, built on the SDK's client: it reads the definition, calls tools
/// with the provenance the harness sends, and answers elicitations from an <see cref="ElicitationScript"/>.
/// </summary>
public sealed class HarnessClient : IAsyncDisposable
{
    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<ProgressNotificationParams> ProgressInfo =
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ProgressNotificationParams>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ProgressNotificationParams));

    private readonly McpClient _client;

    // Each call that collects progress names its own token. One handler serves the client's whole life, so a progress
    // notification the transport dispatches after the call's answer still reaches the call's log.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProgressLog> _progress = new(StringComparer.Ordinal);
    private readonly IAsyncDisposable _progressHandler;

    private HarnessClient(McpClient client, ElicitationScript script)
    {
        _client = client;
        Script = script;
        _progressHandler = client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (notification, _) =>
            {
                if (JsonSerializer.Deserialize(notification.Params, ProgressInfo) is { } reported
                    && reported.ProgressToken.ToString() is { } token
                    && _progress.TryGetValue(token, out var log))
                    log.Add(reported.Progress);
                return default;
            });
    }

    /// <summary>What the harness answers and saw.</summary>
    public ElicitationScript Script { get; }

    /// <summary>The instructions the server answered at connection.</summary>
    public string? Instructions => _client.ServerInstructions;

    /// <summary>Connects with a bearer token, reading the definition's <c>server/discover</c> on the way.</summary>
    public static async Task<HarnessClient> ConnectAsync(HttpClient http, string token, ElicitationScript? script = null)
    {
        script ??= new ElicitationScript();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
            },
            http,
            ownsHttpClient: false);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions { Handlers = new McpClientHandlers { ElicitationHandler = (request, _) => script.HandleAsync(request) } });
        return new HarnessClient(client, script);
    }

    /// <summary>The whole <c>server/discover</c> result: the cache hints and the agent's <c>_meta</c> included.</summary>
    public async Task<DiscoverResult> DiscoverAsync() =>
        await _client.SendRequestAsync<DiscoverRequestParams, DiscoverResult>(
            RequestMethods.ServerDiscover, new DiscoverRequestParams());

    /// <summary>The agent's settings, from <c>server/discover</c>'s <c>_meta</c>.</summary>
    public async Task<AgentSettings?> AgentSettingsAsync()
    {
        var discovered = await DiscoverAsync();
        return discovered.Meta?[McpKeys.Agent] is { } node ? JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.AgentSettings) : null;
    }

    /// <summary>The server's tools.</summary>
    public async Task<IList<Tool>> ListToolsAsync() =>
        [.. (await _client.ListToolsAsync()).Select(t => t.ProtocolTool)];

    /// <summary>How the harness runs a tool, from the tool's <c>_meta</c>.</summary>
    public static ToolSettings? SettingsOf(Tool tool) =>
        tool.Meta?[McpKeys.Tool] is { } node ? JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.ToolSettings) : null;

    /// <summary>What only the person's surface reads of a result, from its <c>_meta</c>.</summary>
    public static ResultMeta? ResultMetaOf(CallToolResult result) =>
        result.Meta?[McpKeys.Result] is { } node ? JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.ResultMeta) : null;

#pragma warning disable MCPEXP005 // the skills extension is experimental
    /// <summary>The skills the server serves.</summary>
    public async Task<IList<Skill>> ListSkillsAsync() => await _client.ListSkillsAsync();
#pragma warning restore MCPEXP005

    /// <summary>Calls a tool as the harness does, with the provenance of a turn.</summary>
    /// <param name="tool">The tool's name.</param>
    /// <param name="arguments">The call's flat arguments.</param>
    /// <param name="call">The provenance; a turn of a conversation when absent.</param>
    /// <param name="progress">Collects the progress the call reports, when given.</param>
    public async Task<CallToolResult> CallAsync(
        string tool, IDictionary<string, JsonElement>? arguments = null, CallMeta? call = null,
        ProgressLog? progress = null)
    {
        string? token = null;
        if (progress is not null)
        {
            token = "progress-" + Guid.NewGuid().ToString("N");
            _progress[token] = progress;
        }

        return await _client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments,
            Meta = new JsonObject
            {
                ["progressToken"] = token,
                [McpKeys.Call] = JsonSerializer.SerializeToNode(
                    call ?? new CallMeta
                    {
                        ConversationId = "conversation-1",
                        TurnId = "turn-1",
                        CallId = "call-" + Guid.NewGuid().ToString("N"),
                        Attended = true,
                        TimeZone = "Europe/Madrid",
                    },
                    AgentMcpJsonContext.Default.CallMeta),
            },
        });
    }

    /// <summary>Calls a tool with no provenance in its <c>_meta</c>, as a client that is not the harness would.</summary>
    public async Task<CallToolResult> CallWithoutProvenanceAsync(string tool, IDictionary<string, JsonElement>? arguments = null) =>
        await _client.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = arguments });

    // ---- events --------------------------------------------------------------------------------

    /// <summary>The event types the server lists, from <c>events/list</c>.</summary>
    public async Task<EventsListResult> ListEventsAsync()
    {
        var answer = await _client.SendRequestAsync(new JsonRpcRequest { Method = EventProtocol.List, Params = new JsonObject() });
        return JsonSerializer.Deserialize(answer.Result, AgentMcpJsonContext.Default.EventsListResult)!;
    }

    /// <summary>One <c>events/poll</c>; a refusal throws the <see cref="McpProtocolException"/> the server answered.</summary>
    public async Task<EventPollResult> PollEventAsync(
        string name, IDictionary<string, JsonElement>? arguments = null, string? cursor = null, int? maxEvents = null, long? maxAgeMs = null)
    {
        var request = new EventPollRequest
        {
            Name = name,
            Arguments = arguments is null ? null : JsonSerializer.SerializeToElement(arguments, AgentMcpJsonContext.Default.DictionaryStringJsonElement),
            Cursor = cursor,
            MaxEvents = maxEvents,
            MaxAgeMs = maxAgeMs,
        };
        var answer = await _client.SendRequestAsync(Routed(EventProtocol.Poll, name, JsonSerializer.SerializeToNode(request, AgentMcpJsonContext.Default.EventPollRequest)));
        return JsonSerializer.Deserialize(answer.Result, AgentMcpJsonContext.Default.EventPollResult)!;
    }

    /// <summary>Opens an <c>events/stream</c> and collects what it sends until it ends.</summary>
    public EventStreamLog StreamEvents(
        string name, IDictionary<string, JsonElement>? arguments = null, string? cursor = null, long? heartbeatMs = null)
    {
        var id = "stream-" + Guid.NewGuid().ToString("N");
        var log = new EventStreamLog();
        var registrations = new List<IAsyncDisposable>
        {
            _client.RegisterNotificationHandler(EventProtocol.NotifyActive, (n, _) => log.Take(id, n, a => log.Add(a), AgentMcpJsonContext.Default.EventActive)),
            _client.RegisterNotificationHandler(EventProtocol.NotifyEvent, (n, _) => log.Take(id, n, e => log.Add(e), AgentMcpJsonContext.Default.EventOccurrence)),
            _client.RegisterNotificationHandler(EventProtocol.NotifyHeartbeat, (n, _) => log.Take(id, n, h => log.Add(h), AgentMcpJsonContext.Default.EventHeartbeat)),
            _client.RegisterNotificationHandler(EventProtocol.NotifyTerminated, (n, _) => log.Take(id, n, t => log.Add(t), AgentMcpJsonContext.Default.EventTerminated)),
        };
        var request = new EventStreamRequest
        {
            Name = name,
            Arguments = arguments is null ? null : JsonSerializer.SerializeToElement(arguments, AgentMcpJsonContext.Default.DictionaryStringJsonElement),
            Cursor = cursor,
            HeartbeatMs = heartbeatMs,
        };
        var routed = Routed(EventProtocol.Stream, name, JsonSerializer.SerializeToNode(request, AgentMcpJsonContext.Default.EventStreamRequest));
        routed.Id = new RequestId(id);
        log.Completion = Task.Run(async () =>
        {
            try
            {
                await _client.SendRequestAsync(routed);
            }
            finally
            {
                foreach (var registration in registrations)
                    await registration.DisposeAsync();
            }
        });
        return log;
    }

    private static JsonRpcRequest Routed(string method, string name, JsonNode? parameters)
    {
#pragma warning disable MCPEXP002 // the routing name is how the SDK sets Mcp-Name
        return new JsonRpcRequest { Method = method, Params = parameters, Context = new JsonRpcMessageContext { RoutingName = name } };
#pragma warning restore MCPEXP002
    }

    public async ValueTask DisposeAsync()
    {
        await _progressHandler.DisposeAsync();
        await _client.DisposeAsync();
    }
}

/// <summary>What an <c>events/stream</c> sent, as it arrives; a test awaits the frames it expects.</summary>
public sealed class EventStreamLog
{
    private readonly Lock _gate = new();
    private readonly List<object> _frames = [];
    private readonly List<(Func<object, bool> Wants, TaskCompletionSource<object> Waiter)> _waiting = [];

    /// <summary>Completes when the stream's request answers: it ended, or failed.</summary>
    public Task Completion { get; internal set; } = Task.CompletedTask;

    /// <summary>The frames received so far, in order.</summary>
    public IReadOnlyList<object> Frames
    {
        get { lock (_gate) return [.. _frames]; }
    }

    internal ValueTask Take<T>(string id, JsonRpcNotification notification, Action<T> add, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        where T : class
    {
        if (notification.Params?["_meta"]?[EventProtocol.SubscriptionId]?.ToString() == id
            && notification.Params.Deserialize(info) is { } frame)
            add(frame);
        return default;
    }

    internal void Add(object frame)
    {
        lock (_gate)
        {
            _frames.Add(frame);
            foreach (var (wants, waiter) in _waiting.ToList())
                if (wants(frame) && _waiting.Remove((wants, waiter)))
                    waiter.TrySetResult(frame);
        }
    }

    /// <summary>The next frame of type <typeparamref name="T"/> after those already taken by earlier calls of this method.</summary>
    public Task<T> NextAsync<T>(CancellationToken cancellationToken = default)
        where T : class
    {
        lock (_gate)
        {
            var seen = _taken.GetValueOrDefault(typeof(T));
            var found = _frames.OfType<T>().Skip(seen).FirstOrDefault();
            if (found is not null)
            {
                _taken[typeof(T)] = seen + 1;
                return Task.FromResult(found);
            }

            var waiter = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((f => f is T, waiter));
            return Await(waiter, cancellationToken);
        }

        async Task<T> Await(TaskCompletionSource<object> waiter, CancellationToken token)
        {
            var frame = (T)await waiter.Task.WaitAsync(token).ConfigureAwait(false);
            lock (_gate)
                _taken[typeof(T)] = _frames.OfType<T>().ToList().IndexOf(frame) + 1;
            return frame;
        }
    }

    private readonly Dictionary<Type, int> _taken = [];
}
