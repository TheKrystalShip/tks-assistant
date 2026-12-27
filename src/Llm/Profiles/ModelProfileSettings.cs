namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// Values for a model profile, every one optional: a family's registration, one of its variants, or the host's
/// overrides (<c>Llm:Profile</c>). A value left unset is taken from the next source in the order the resolver reads
/// them (<see cref="ModelProfileResolver"/>).
/// </summary>
public sealed class ModelProfileSettings
{
    /// <summary>The base prompt file, in the prompts directory, named for the exact model: <c>base.&lt;family&gt;-&lt;variant&gt;.md</c>.</summary>
    public string? BasePrompt { get; set; }

    /// <summary>What people call the model, such as <c>Gemma 4 12B</c>.</summary>
    public string? Title { get; set; }

    /// <summary>Sampling temperature.</summary>
    public double? Temperature { get; set; }

    /// <summary>Nucleus cut-off. Unset everywhere leaves the server's own.</summary>
    public double? TopP { get; set; }

    /// <summary>Top-k limit. Unset everywhere leaves the server's own.</summary>
    public int? TopK { get; set; }

    /// <summary>How llama.cpp renders the family.</summary>
    public DialectSettings? LlamaCpp { get; set; }

    /// <summary>How Ollama renders the family.</summary>
    public DialectSettings? Ollama { get; set; }

    /// <summary>How the LiteRT-LM engine renders the family.</summary>
    public DialectSettings? LiteRtLm { get; set; }
}

/// <summary>Values for how one backend renders a family, every one optional (see <see cref="ModelProfileSettings"/>).</summary>
public sealed class DialectSettings
{
    /// <summary>The registered schema projection tool schemas are written through (<see cref="ISchemaProjection.Name"/>).</summary>
    public string? SchemaProjection { get; set; }

    /// <summary>
    /// The chat-template variable that turns reasoning on, sent in <c>chat_template_kwargs</c> in both states. Empty
    /// sends none. Read by llama.cpp.
    /// </summary>
    public string? ThinkingTemplateKwarg { get; set; }

    /// <summary>
    /// Special tokens the model may not sample on a request that has reasoning off and ends on the person's message.
    /// Each must tokenize to one token on the server. Empty bars nothing. Needs logit bias.
    /// </summary>
    public string[]? BarredTokensWithoutThinking { get; set; }

    /// <summary>
    /// Special tokens the model may not sample on a request whose tool choice is <c>none</c>: the tokens that open a
    /// tool call, so a model asked to answer with its tools off answers in text. Each must tokenize to one token on the
    /// server. Empty bars nothing. Needs logit bias.
    /// </summary>
    public string[]? BarredTokensWithoutTools { get; set; }

    /// <summary>How a system message after the first is sent: as one, or as a reminder the person's turn carries.</summary>
    public LaterSystemMessages? LaterSystemMessages { get; set; }

    /// <summary>How the reasoning of the turn's earlier tool rounds goes back to the model with reasoning on.</summary>
    public ReasoningReplay? ReasoningReplay { get; set; }

    /// <summary>
    /// The chat-template variable that keeps the reasoning of tool rounds the person's side has spoken after, sent on a
    /// request that replays reasoning past a picture a tool showed: the picture stands in a message of the person's side.
    /// Empty sends none. Read by llama.cpp.
    /// </summary>
    public string? KeepThinkingTemplateKwarg { get; set; }

    /// <summary>The side in pixels of the square tile the family reads a picture in, one token each. Read by llama.cpp.</summary>
    public int? PictureTile { get; set; }

    /// <summary>
    /// The most tokens a picture comes to. With <see cref="PictureTile"/>, every picture is scaled to fill it before it is
    /// sent; without, pictures go as they are. The server's own maximum is no less.
    /// </summary>
    public int? PictureTokens { get; set; }

    /// <summary>
    /// Text that appears in the served template's rendering of the probe conversation only when the template belongs to
    /// the family, every marker together. Empty means the family cannot be detected on this backend.
    /// </summary>
    public string[]? ProbeMarkers { get; set; }
}

/// <summary>How a system message after the conversation's first is sent.</summary>
public enum LaterSystemMessages
{
    /// <summary>As a system message, where it stands.</summary>
    Keep,

    /// <summary>
    /// As a user message where it stands, its text inside <c>&lt;system-reminder&gt;</c>, for a template that accepts a system
    /// message only first. The base prompts read a <c>&lt;system-reminder&gt;</c> as facts the harness gives, not a request.
    /// </summary>
    Reminder,

    /// <summary>
    /// At the end of the first, a blank line between them, for a model trained on one system turn that holds everything:
    /// the instructions, what is known of the person and the tools. Only a message that stands with the first, before any
    /// other, is joined; one further on stays where it is.
    /// </summary>
    JoinFirst,
}

/// <summary>
/// How the reasoning of a tool round goes back to the model in the rounds that follow it, within one turn. Reasoning is
/// never stored for the model and never sent for an earlier turn.
/// </summary>
public enum ReasoningReplay
{
    /// <summary>Not sent: the model reads its tool calls without the reasoning that led to them.</summary>
    None,

    /// <summary>
    /// As <c>reasoning_content</c> on each assistant message that calls tools after the person's last message, on a
    /// request with reasoning on, for a template that renders it there.
    /// </summary>
    ReasoningContent,
}
