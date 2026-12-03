namespace TheKrystalShip.Agent.Contracts;

/// <summary>The keys of <see cref="ContextBreakdown.Lines"/>, which are stable: a surface names a line by its key.</summary>
public static class ContextLineKeys
{
    /// <summary>The base prompt and its steering note, with the template's overhead for the system message.</summary>
    public const string SystemPrompt = "system-prompt";

    /// <summary>The agent's own instructions, the plugin appendix of the system prompt.</summary>
    public const string ProductInstructions = "product-instructions";

    /// <summary>The harness's own tools on offer.</summary>
    public const string BaseTools = "base-tools";

    /// <summary>The agent's tools, every one it declares.</summary>
    public const string ProductTools = "product-tools";

    /// <summary>The skills catalog in the system prompt and the skills the conversation loaded.</summary>
    public const string Skills = "skills";

    /// <summary>What the harness remembers of the person and sends before the conversation.</summary>
    public const string Memory = "memory";

    /// <summary>The checkpoint summary that stands for the conversation's folded history.</summary>
    public const string Summary = "summary";

    /// <summary>What the person wrote: prompts with their attachments' text, steers and the turn's reminder.</summary>
    public const string Messages = "messages";

    /// <summary>What the model answered in text.</summary>
    public const string Replies = "replies";

    /// <summary>Every tool round trip but a skill's: the calls with their arguments, and their results.</summary>
    public const string ToolCalls = "tool-calls";

    /// <summary>The pictures in the request. <see cref="ContextLine.Count"/> is how many.</summary>
    public const string Images = "images";

    /// <summary>Every key, in the order <see cref="ContextBreakdown.Lines"/> lists them.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        SystemPrompt, ProductInstructions, BaseTools, ProductTools, Skills, Memory, Summary,
        Messages, Replies, ToolCalls, Images,
    ];
}

/// <summary>
/// The answer of <c>POST /people/{subject}/conversations/{id}/warm</c> and of <c>conversations.warm</c>: whether the
/// harness started reading the conversation's next request ahead of the person's message. False when warming is off, or a
/// turn is running in the conversation.
/// </summary>
public sealed record ConversationWarming
{
    public bool Warming { get; set; }
}

/// <summary>One line of a context breakdown.</summary>
public sealed record ContextLine
{
    /// <summary>One of <see cref="ContextLineKeys"/>.</summary>
    public string Key { get; set; } = "";

    /// <summary>The tokens the line takes in the request, counted by the model's tokenizer.</summary>
    public int Tokens { get; set; }

    /// <summary>How many things the line counts, where that is worth saying: the deferred tools and the images. Absent otherwise.</summary>
    public int? Count { get; set; }
}

/// <summary>
/// The answer of <c>GET /people/{subject}/conversations/{id}/context</c> and of <c>context.breakdown</c>: what is in the
/// conversation's context window now, itemized. Every line is counted by the model's own tokenizer over the prompt its
/// chat template renders, so the lines add up to <c>tokens</c>, the size of the request the model reads. A
/// backend that cannot count says so (<c>countAvailable</c>) and gives no lines.
/// </summary>
public sealed record ContextBreakdown
{
    /// <summary>
    /// Whether the backend counted the request. False when it has no tokenizer to ask or could not be reached: then
    /// <c>lines</c> is empty and <c>tokens</c> and <c>freeTokens</c> are absent.
    /// </summary>
    public bool CountAvailable { get; set; }

    /// <summary>Every <see cref="ContextLineKeys"/> line, in that order, those with nothing in them with 0 tokens. Empty when the count is unavailable.</summary>
    public IReadOnlyList<ContextLine> Lines { get; set; } = [];

    /// <summary>The tokens of every line: the request's size. Absent when the count is unavailable.</summary>
    public int? Tokens { get; set; }

    /// <summary>The model's context window in tokens.</summary>
    public int WindowTokens { get; set; }

    /// <summary>
    /// The tokens kept free for the reply: the window's reserve share. The conversation is compacted when the request
    /// grows past the window less this.
    /// </summary>
    public int ReserveTokens { get; set; }

    /// <summary>The tokens left before compaction: the window less <c>reserveTokens</c> less <c>tokens</c>, never below 0. Absent when the count is unavailable.</summary>
    public int? FreeTokens { get; set; }

    /// <summary>
    /// Whether the figures are those of the request a turn is working on now, its tool results so far included. When
    /// false they are the request the conversation's next turn would open with, before that turn's own prompt.
    /// </summary>
    public bool Running { get; set; }

    /// <summary>
    /// The backend's own count of the conversation's latest request, with its window; absent when the backend has counted
    /// none. A surface can show it beside the lines.
    /// </summary>
    public TurnUsage? Measured { get; set; }
}
