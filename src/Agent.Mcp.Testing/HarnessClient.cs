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

    private HarnessClient(McpClient client, ElicitationScript script)
    {
        _client = client;
        Script = script;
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
        await using var registration = progress is null
            ? null
            : _client.RegisterNotificationHandler(
                NotificationMethods.ProgressNotification,
                (notification, _) =>
                {
                    if (JsonSerializer.Deserialize(notification.Params, ProgressInfo) is { } reported)
                        progress.Add(reported.Progress);
                    return default;
                });

        return await _client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments,
            Meta = new JsonObject
            {
                ["progressToken"] = progress is null ? null : "progress-1",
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

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
