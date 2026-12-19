namespace TheKrystalShip.Agent.Contracts;

// The agents the harness serves, and the standing grant it holds for each person. They follow the
// compatibility rule of PluginProfile: a reader ignores every property it does not know.

/// <summary>An agent the harness serves: one product's assistant, read from that product's MCP server.</summary>
public sealed record AgentInfo
{
    /// <summary>The agent's id, which every conversation, memory line, approval and schedule is filed under.</summary>
    public string Id { get; set; } = "";

    /// <summary>What a person is shown.</summary>
    public string Name { get; set; } = "";

    /// <summary>The application at the identity provider whose <c>assistant.use</c> action opens the agent.</summary>
    public string Application { get; set; } = "";

    /// <summary>
    /// The content hash of the profile the agent's turns run under now; absent while the harness has read no
    /// definition from the agent's server. A turn names it, or names none to run under the current one.
    /// </summary>
    public string? ProfileHash { get; set; }

    /// <summary>When the definition was last read; absent when it never was.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>Why the last read failed; absent when it succeeded.</summary>
    public string? Problem { get; set; }

    /// <summary>
    /// False when the agent's definition turns the person's memory off, so a surface offers no memory page for it; absent
    /// when the agent has the memory.
    /// </summary>
    public bool? Memory { get; set; }
}

/// <summary>The answer to <c>GET /agents</c>.</summary>
public sealed record AgentList
{
    public IReadOnlyList<AgentInfo> Agents { get; set; } = [];
}

/// <summary>
/// The body of <c>PUT /people/{subject}/grant</c>: a live access token of the person for the assistant
/// application, which the harness trades at the identity provider for the person's standing grant.
/// </summary>
public sealed record GrantStart
{
    /// <summary>The access token. Never logged and never stored; it is the subject of one exchange.</summary>
    public string Token { get; set; } = "";
}

/// <summary>Where a person's grant stands. Never carries the grant itself.</summary>
public sealed record GrantState
{
    /// <summary>Whether the harness holds a grant for the person that has not ended.</summary>
    public bool Active { get; set; }

    /// <summary>When the grant was started.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When the identity provider last accepted the grant's use or renewal.</summary>
    public DateTimeOffset? UsedAt { get; set; }

    /// <summary>When the grant ended; absent while it has not.</summary>
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>Why it ended, as the identity provider said; absent while it has not.</summary>
    public string? EndedBecause { get; set; }
}

/// <summary>One tool of an agent's catalog, as the chat's options menu lists it.</summary>
public sealed record ToolInfo
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>One of <see cref="ToolClasses"/>.</summary>
    public string Class { get; set; } = ToolClasses.Read;

    /// <summary>Whether the tool stays out of the model's catalog until it searches for it.</summary>
    public bool Deferred { get; set; }

    /// <summary>The JSON Schema of the tool's arguments.</summary>
    public System.Text.Json.JsonElement Parameters { get; set; }
}

/// <summary>The answer to <c>GET /tools</c>: the tools of the agent's definition the model may be offered, hidden ones left out.</summary>
public sealed record ToolList
{
    public IReadOnlyList<ToolInfo> Tools { get; set; } = [];
}

/// <summary>The groups of <see cref="ToolSwitchInfo.Group"/>.</summary>
public static class ToolGroups
{
    /// <summary>The harness's own tools.</summary>
    public const string Assistant = "assistant";

    /// <summary>The harness's schedule and event tools, which the monitor stands in for.</summary>
    public const string Schedules = "schedules";

    /// <summary>The tools of the agent's own server.</summary>
    public const string Agent = "agent";
}

/// <summary>One tool an agent's model may be offered, and the operators' switch of it.</summary>
public sealed record ToolSwitchInfo
{
    /// <summary>The tool's name, as the model calls it.</summary>
    public string Name { get; set; } = "";

    /// <summary>The tool's description, as the model reads it; its first sentence says what it does.</summary>
    public string Description { get; set; } = "";

    /// <summary>One of <see cref="ToolGroups"/>.</summary>
    public string Group { get; set; } = ToolGroups.Agent;

    /// <summary>Whether the model is offered it.</summary>
    public bool On { get; set; }

    /// <summary>Whether an operator may switch it; the tools the loop itself stands on may not be.</summary>
    public bool Switchable { get; set; }

    /// <summary>The subject of the operator who switched it last; absent while it stands at the host's default.</summary>
    public string? By { get; set; }

    /// <summary>When it was switched last; absent while it stands at the host's default.</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>
    /// For a tool that makes work which stands after the turn (monitors, schedules, event subscriptions), how much of it stands
    /// for the agent now, everyone's; absent for any other tool.
    /// </summary>
    public int? Standing { get; set; }
}

/// <summary>
/// The answer to <c>GET /tools/switches</c> and <c>PUT /tools/switches/{tool}</c>: every tool the agent's model may be
/// offered, the harness's in the order it offers them and then the agent's own, each with its switch.
/// </summary>
public sealed record ToolSwitchList
{
    public IReadOnlyList<ToolSwitchInfo> Tools { get; set; } = [];
}

/// <summary>The body of <c>PUT /tools/switches/{tool}</c>.</summary>
public sealed record ToolSwitchSet
{
    /// <summary>Whether the tool is to be offered.</summary>
    public bool On { get; set; }
}

/// <summary>One skill of an agent's catalog, without its instructions.</summary>
public sealed record SkillInfo
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";
}

/// <summary>The answer to <c>GET /skills</c>: the skills of the agent's definition.</summary>
public sealed record SkillList
{
    public IReadOnlyList<SkillInfo> Skills { get; set; } = [];
}
