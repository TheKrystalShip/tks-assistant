namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The role of a participant in an LLM conversation.
/// </summary>
public enum LlmRole
{
    System,
    User,
    Assistant,
    Tool
}

/// <summary>
/// A single message in an LLM conversation. Transport-agnostic so it can be
/// reused across backends. Carries optional tool-calling fields:
/// <see cref="ToolCalls"/> on an assistant turn that requests tool execution,
/// and <see cref="ToolName"/> on a tool-result turn.
/// </summary>
public record LlmMessage(LlmRole Role, string Content)
{
    /// <summary>
    /// Whether the message carries pictures a tool showed the model: it stands in the person's role, and nobody said it, so
    /// the turn it is in goes on.
    /// </summary>
    public bool FromTool { get; init; }

    /// <summary>Tool calls requested by the model (assistant turns only).</summary>
    public IReadOnlyList<LlmToolCall>? ToolCalls { get; init; }

    /// <summary>The tool this message carries the result of (tool turns only).</summary>
    public Tool? ToolName { get; init; }

    /// <summary>
    /// The id of the call this message answers (tool turns only), when the call had one. A backend
    /// that pairs a result with its call by id reads it from here; one that pairs by tool name reads
    /// <see cref="ToolName"/>.
    /// </summary>
    public string? ToolCallId { get; init; }

    /// <summary>The skill the harness loaded with the call this message answers (tool turns only): its text ends the message.</summary>
    public LoadedSkill? Skill { get; init; }

    /// <summary>
    /// Whether <see cref="Skill"/> is what the model goes on from, because the call did nothing: it was held back until the
    /// skill's steps are read, or it failed.
    /// </summary>
    public bool SkillAnswers { get; init; }

    /// <summary>
    /// The length of what the call answered, when the message stands shorter to fit the window (tool turns only): as a one-line
    /// account, as a reference to a newer copy, without the skill it held, or cut. Null when it stands whole.
    /// </summary>
    public int? WholeLength { get; init; }

    /// <summary>Whether the message stands shorter than the call answered (<see cref="WholeLength"/>).</summary>
    public bool Cleared => WholeLength is not null;

    /// <summary>
    /// Images shown to the model beside <see cref="Content"/>, on a turn that carries any.
    /// </summary>
    /// <remarks>
    /// A message without them reaches the wire exactly as it did before they existed, so a
    /// text-only conversation is unaffected by their presence in the model. They belong on a user
    /// turn: it is what a person shows the model, and no backend here reads them anywhere else.
    /// </remarks>
    public IReadOnlyList<LlmImage>? Images { get; init; }

    /// <summary>
    /// The reasoning the model wrote before the calls of an assistant turn that requests tools, for the rest of the
    /// turn it belongs to. The agent loop sets it on each round it generates in the turn it is running. The store keeps
    /// a turn's reasoning for the record only, never on a message it replays, so a replayed history carries none. A
    /// backend sends it only where the model profile's dialect says how (<see cref="Profiles.ReasoningReplay"/>).
    /// </summary>
    public string? Reasoning { get; init; }

    public static LlmMessage System(string content) => new(LlmRole.System, content);
    public static LlmMessage User(string content) => new(LlmRole.User, content);

    /// <summary>A question asked about the images it carries.</summary>
    public static LlmMessage User(string content, IReadOnlyList<LlmImage> images) =>
        new(LlmRole.User, content) { Images = images };
    public static LlmMessage Assistant(string content) => new(LlmRole.Assistant, content);

    /// <summary>An assistant turn that requests one or more tool calls.</summary>
    public static LlmMessage AssistantToolCalls(IReadOnlyList<LlmToolCall> toolCalls) =>
        new(LlmRole.Assistant, string.Empty) { ToolCalls = toolCalls };

    /// <summary>A tool-result turn feeding output back to the model.</summary>
    public static LlmMessage Tool(Tool toolName, string content, string? callId = null) =>
        new(LlmRole.Tool, content) { ToolName = toolName, ToolCallId = callId };

    /// <summary>
    /// This result as <paramref name="content"/>, to fit the window. The skill it ended with is no longer loaded once
    /// <paramref name="content"/> does not end with its text.
    /// </summary>
    public LlmMessage Shortened(string content)
    {
        var holds = Skill is { } skill && content.EndsWith(skill.Text, StringComparison.Ordinal);
        return this with
        {
            Content = content, WholeLength = WholeLength ?? Content.Length, Skill = holds ? Skill : null, SkillAnswers = holds && SkillAnswers,
        };
    }

    /// <summary>This result as one that ends with <paramref name="skill"/>, loaded with a call that <paramref name="failed"/> or not.</summary>
    public LlmMessage EndingWith(LoadedSkill? skill, bool failed) =>
        skill is null ? this : this with { Skill = skill, SkillAnswers = failed };
}
