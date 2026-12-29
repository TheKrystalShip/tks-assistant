using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// The agent's settings, in <c>com.thekrystalship/agent</c>. Every field absent means the harness's own default.
/// </summary>
public sealed record AgentSettings
{
    /// <summary>The most model requests one turn makes, the last with tools disabled; absent: unlimited.</summary>
    public int? Steps { get; init; }

    /// <summary>The share of <see cref="Steps"/> at which the model is told once how many it used, strictly between 0 and 1.</summary>
    public double? BudgetWarningRatio { get; init; }

    /// <summary>The agent's default permission rules, with <c>title</c> for the rules a conversation may set for itself.</summary>
    public PermissionRule[]? Permissions { get; init; }

    /// <summary>The rules a turn nobody started also runs under.</summary>
    public PermissionRule[]? Unattended { get; init; }

    /// <summary>The groups of base person fields the agent reads besides <c>core</c>.</summary>
    public string[]? PersonGroups { get; init; }

    /// <summary>The agent's own person fields, read by it alone.</summary>
    public PersonField[]? PersonFields { get; init; }

    /// <summary>
    /// Where the agent's files stand in the file space the model reads, set by <c>AgentMcpOptions.AddAgentFiles</c>;
    /// absent mounts none.
    /// </summary>
    public AgentMount? Mount { get; init; }

    /// <summary>What the person may say beside requests in a voice session; the harness matches it with no model. Absent: none.</summary>
    public VoiceCommand[]? VoiceCommands { get; init; }

    /// <summary>
    /// How the agent's knowledge is placed beside a message: the most documents, whole or as their best passages, their
    /// links followed, a budget and floors of its own. Absent: the best passages over the deployment's floor. The server
    /// refuses to start on a fault (<see cref="ProfileKnowledge.Problems"/>).
    /// </summary>
    public ProfileKnowledge? Knowledge { get; init; }

    /// <summary>Whether the agent has the person's memory; false turns it off. Absent: it has.</summary>
    public bool? Memory { get; init; }

    /// <summary>
    /// The modes a conversation may be set to, of <see cref="ConversationModes"/>, the first the one it begins in: an agent whose
    /// changes a person may want asked about, made at once or only planned. Absent: none.
    /// </summary>
    public string[]? Modes { get; init; }

    /// <summary>
    /// The tool whose text the harness puts beside a person's message: what the agent knows as they write, such as what is
    /// open on their computer. It is hidden, of class read, and called with no arguments before each turn a message of the
    /// person's starts. It has a second; a turn goes on without what is late, failed or empty. Absent: none.
    /// </summary>
    public string? Beside { get; init; }

    /// <summary>
    /// From how many calls that change something on the harness asks, after the answer, for the shortest way to what the person
    /// wanted, and saves it as a line of their memory. For an agent whose requests come again and whose way there is found by trying. It needs
    /// <see cref="Memory"/>. Absent: never.
    /// </summary>
    public int? LearnsAfter { get; init; }

    /// <summary>
    /// Sub-agents of a kind of their own, each for one job, which a tool's result starts (<see cref="ToolOutcome.WithHelper"/>). Absent: none.
    /// </summary>
    public AgentHelper[]? Helpers { get; init; }
}

/// <summary>
/// A sub-agent with instructions and tools of its own. The person sees it, writes to it and stops it as any sub-agent; the
/// agent's own model reads nothing of it but its report.
/// </summary>
public sealed record AgentHelper
{
    /// <summary>What a result names it by.</summary>
    public string Name { get; init; } = "";

    /// <summary>Its instructions, in place of the agent's.</summary>
    public string Instructions { get; init; } = "";

    /// <summary>
    /// Every tool it is offered: the agent's own, which are declared hidden when the agent's model is not to have them, and the
    /// harness's, such as <c>web_search</c>. It has no other.
    /// </summary>
    public string[] Tools { get; init; } = [];

    /// <summary>The most model requests of one turn; absent: unlimited.</summary>
    public int? Steps { get; init; }

    /// <summary>Whether it reasons before it answers; absent: the harness's default.</summary>
    public bool? Think { get; init; }

    /// <summary>
    /// The tool a call of which has to have succeeded before it may end its turn, so the tool decides when the job is over: it
    /// answers without an error when it is done and when there is no use in going on. Absent: it ends when it stops.
    /// </summary>
    public string? Until { get; init; }

    /// <summary>What it reads when it stops before that. Required with <see cref="Until"/>.</summary>
    public string? UntilNote { get; init; }
}

/// <summary>Declares an agent's settings on the server that serves it, over any transport.</summary>
public static class AgentSettingsServer
{
    private const int DiscoverTtlMs = 300_000;

    /// <summary>
    /// Has <paramref name="server"/> answer <c>server/discover</c> with <paramref name="settings"/> and with how long the
    /// definition holds. A web host's <c>AddAgentMcp</c> does it itself.
    /// </summary>
    /// <example>
    /// <code>
    /// var options = new McpServerOptions { ToolCollection = [.. host.Tools] }.DeclareAgent(new AgentSettings { Beside = "open_windows" });
    /// </code>
    /// </example>
    public static McpServerOptions DeclareAgent(this McpServerOptions server, AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(settings);
        server.Filters.Message.OutgoingFilters.Add(next => (context, token) =>
        {
            Describe(context, settings);
            return next(context, token);
        });
        return server;
    }

    /// <summary>
    /// Has <paramref name="server"/> call <paramref name="told"/> when a turn that called one of its tools has ended. The harness tells
    /// an agent that is a program of its machine, and no other.
    /// </summary>
    public static McpServerOptions OnTurnEnded(this McpServerOptions server, Action<TurnEnded> told)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(told);
        server.Handlers.NotificationHandlers =
        [
            .. server.Handlers.NotificationHandlers ?? [],
            new(McpKeys.TurnEnded, (notification, _) =>
            {
                if (notification.Params?.Deserialize(AgentMcpCoreJsonContext.Default.TurnEnded) is { } ended)
                    told(ended);
                return default;
            }),
        ];
        return server;
    }

    /// <summary>
    /// Tells the harness that something this server told the progress of (<see cref="ToolOutcome.WithProgress"/>) is over or has changed: the
    /// monitors of it look now. For an agent that is a program of the harness's machine; a server over HTTP is not heard.
    /// </summary>
    public static Task LookAgainAsync(this McpServer server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.SendNotificationAsync(McpKeys.LookAgain, cancellationToken);
    }

    private static void Describe(MessageContext context, AgentSettings settings)
    {
        if (context.JsonRpcMessage is not JsonRpcResponse { Result: JsonObject result } || !result.ContainsKey("supportedVersions"))
            return;

        result["ttlMs"] = DiscoverTtlMs;
        result["cacheScope"] = "private";
        var meta = result["_meta"] as JsonObject ?? [];
        meta[McpKeys.Agent] = JsonSerializer.SerializeToNode(settings, AgentMcpCoreJsonContext.Default.AgentSettings);
        result["_meta"] = meta;
    }
}
