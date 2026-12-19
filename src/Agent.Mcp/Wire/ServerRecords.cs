using System.Text.Json.Serialization;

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
    /// Where the agent's files stand in the file space the model reads, set by <see cref="AgentMcpOptions.AddAgentFiles{T}"/>;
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
}

/// <summary>The body of a protected resource's metadata document (RFC 9728), as far as the harness reads it.</summary>
public sealed record ProtectedResourceDocument
{
    [JsonPropertyName("resource")]
    public string Resource { get; init; } = "";

    [JsonPropertyName("authorization_servers")]
    public string[] AuthorizationServers { get; init; } = [];

    [JsonPropertyName("bearer_methods_supported")]
    public string[] BearerMethodsSupported { get; init; } = ["header"];
}
