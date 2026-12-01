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
    private readonly List<Func<AgentJson, AgentEventType>> _events = [];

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

    /// <summary>
    /// The product's application id at the identity provider, such as <c>galley</c>. A person's token is taken only when it
    /// lists <c>{Application}:assistant.use</c>, the action that opens the agent to a person. Required.
    /// </summary>
    public string Application { get; set; } = "";

    /// <summary>The action a person's token lists to use the agent.</summary>
    internal string UseAction => $"{Application}:assistant.use";

    /// <summary>The identity provider's client id for the assistant.</summary>
    public string AssistantClientId { get; set; } = DefaultAssistantClientId;

    /// <summary>How long a sealed request state stays usable.</summary>
    public TimeSpan StateLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often a client is advised to poll an event type: <c>nextPollMs</c> of <c>events/poll</c>.</summary>
    public TimeSpan EventPollInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal IReadOnlyList<Func<AgentJson, AgentTool>> Tools => _tools;

    internal IReadOnlyList<Func<AgentJson, AgentEventType>> Events => _events;

    /// <summary>Adds a tool, built with the options the server calls it with. Called by the generated registration.</summary>
    public AgentMcpOptions AddTool(Func<AgentJson, AgentTool> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        _tools.Add(create);
        return this;
    }

    /// <summary>
    /// Offers an event type. Its argument and payload records are registered in <see cref="Json"/>. The product publishes
    /// occurrences through <see cref="AgentEventHub"/>, which it takes from its services.
    /// </summary>
    public AgentMcpOptions AddEvent<TArgs, TPayload>(AgentEventDeclaration<TArgs, TPayload> declaration)
        where TArgs : class
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(declaration);
        _events.Add(json => AgentEventType<TArgs, TPayload>.Create(json, declaration));
        return this;
    }

    /// <summary>
    /// Offers a poll-only event type whose occurrences the product reads from its upstream, as the polling person, each time
    /// they poll. Nothing is published to it.
    /// </summary>
    public AgentMcpOptions AddEvent<TArgs, TPayload>(AgentPollEventDeclaration<TArgs, TPayload> declaration)
        where TArgs : class
        where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(declaration);
        _events.Add(json => AgentPolledEventType<TArgs, TPayload>.Create(json, declaration));
        return this;
    }
}
