using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a product declares about its agent. The agent's tools enter only through <see cref="AddTool"/>,
/// which the generated <c>AddGeneratedTools()</c> calls once for each declared tool.
/// </summary>
public sealed class AgentMcpOptions
{
    /// <summary>The configuration section the options bind from unless the product names another.</summary>
    public const string Section = "AgentMcp";

    /// <summary>The client id of the assistant at the identity provider: the actor of a person's token and the subject of its own.</summary>
    public const string DefaultAssistantClientId = "assistant";

    private readonly List<Func<AgentJson, AgentTool>> _tools = [];

    /// <summary>The product's own JSON context, declared with <c>JsonSerializerDefaults.Web</c>. Required.</summary>
    public JsonSerializerContext? Json { get; set; }

    /// <summary>
    /// The agent's instructions, appended to the base prompt: <c>server/discover</c> answers them. They never vary
    /// by person.
    /// </summary>
    public string Instructions { get; set; } = "";

    /// <summary>The agent's settings, answered in <c>com.thekrystalship/agent</c>.</summary>
    public AgentSettings Agent { get; set; } = new();

    /// <summary>
    /// A directory of Agent Skills folders (each with a <c>SKILL.md</c>), served through the skills extension; null
    /// serves none.
    /// </summary>
    public string? SkillsDirectory { get; set; }

    /// <summary>
    /// The key request state is sealed under, 32 bytes or more as base64. Read from <c>AgentMcp:StateKey</c> when the
    /// configuration holds it.
    /// </summary>
    public string? StateKey { get; set; }

    /// <summary>The identity provider's client id for the assistant.</summary>
    public string AssistantClientId { get; set; } = DefaultAssistantClientId;

    /// <summary>How long a sealed request state stays usable.</summary>
    public TimeSpan StateLifetime { get; set; } = TimeSpan.FromHours(24);

    internal IReadOnlyList<Func<AgentJson, AgentTool>> Tools => _tools;

    /// <summary>Adds a tool, built with the options the server calls it with. Called by the generated registration.</summary>
    public AgentMcpOptions AddTool(Func<AgentJson, AgentTool> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        _tools.Add(create);
        return this;
    }
}
