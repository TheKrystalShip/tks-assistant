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
