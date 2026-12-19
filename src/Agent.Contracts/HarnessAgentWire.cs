namespace TheKrystalShip.Agent.Contracts;

// The agents the harness serves, and the headers it calls them with. They follow the compatibility rule of PluginProfile: a
// reader ignores every property it does not know.

/// <summary>An agent the harness serves: one product's assistant, read from that product's MCP server.</summary>
public sealed record AgentInfo
{
    /// <summary>The agent's id, which every conversation, memory line, approval and schedule is filed under.</summary>
    public string Id { get; set; } = "";

    /// <summary>What a person is shown.</summary>
    public string Name { get; set; } = "";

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
/// What the harness asks an agent's header source (<c>POST</c> to the address the agent is configured with): the headers of
/// one call to the agent's server.
/// </summary>
public sealed record AgentHeadersRequest
{
    /// <summary>The agent the call is to.</summary>
    public string Agent { get; set; } = "";

    /// <summary>The person the call acts for; absent when the harness reads the agent's definition, which acts for nobody.</summary>
    public string? Subject { get; set; }

    /// <summary>Whether the person is present: false for work nobody watches (schedules, monitors, events, queued input).</summary>
    public bool Attended { get; set; }
}

/// <summary>
/// A header source's answer: the headers of the call and how long they hold, or a refusal. The harness keeps the headers
/// until shortly before <see cref="Until"/> and never logs them.
/// </summary>
public sealed record AgentHeadersAnswer
{
    /// <summary>The headers to send, by name. Empty when the call needs none.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Until when the headers hold; absent when the harness asks again for the next call.</summary>
    public DateTimeOffset? Until { get; set; }

    /// <summary>Why the call cannot be made as the person; absent when it can.</summary>
    public AgentRefusal? Refusal { get; set; }
}

/// <summary>
/// Why the harness cannot act for a person at an agent. The harness reads none of it: it gives <see cref="Text"/> to the model,
/// <see cref="Notice"/> to the person, and <see cref="Code"/> to a surface, as the source wrote them.
/// </summary>
public sealed record AgentRefusal
{
    /// <summary>The source's own code, which a surface acts on, such as offering to sign in.</summary>
    public string Code { get; set; } = "";

    /// <summary>What the model reads, about the person in the third person: why nothing could be done and what they can do.</summary>
    public string Text { get; set; } = "";

    /// <summary>
    /// What the person reads beside work that is held, addressed to them, as a clause with no closing stop: the harness
    /// writes it after "is suspended:", as in "the assistant's access to your account has ended; sign in again and it goes on".
    /// </summary>
    public string Notice { get; set; } = "";

    /// <summary>
    /// Whether it lasts until the source says the person's access is back (<c>POST /people/{subject}/resume</c>): the
    /// person's work nobody watches is held until then. False when it passes by itself, and nothing is held.
    /// </summary>
    public bool Lasting { get; set; }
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
