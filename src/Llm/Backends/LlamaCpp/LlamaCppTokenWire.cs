using System.Text.Json.Serialization;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// The body of <c>POST /apply-template</c>: the parts of a chat request the chat template reads. The server answers the
/// prompt text it would tokenize for the same request sent to <c>/v1/chat/completions</c>.
/// </summary>
public sealed record LlamaCppTemplateRequest
{
    /// <summary>The model whose template or tokenizer is asked for; a server that holds several sends the request on by it.</summary>
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("messages")] public List<LlamaCppMessage> Messages { get; init; } = [];

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolFunctionPayload>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolChoice { get; init; }

    [JsonPropertyName("parallel_tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ParallelToolCalls { get; init; }

    [JsonPropertyName("chat_template_kwargs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, bool>? ChatTemplateKwargs { get; init; }
}

/// <summary>What <c>POST /apply-template</c> answers: the rendered prompt, the text the model's tokenizer reads.</summary>
public sealed record LlamaCppTemplateAnswer
{
    [JsonPropertyName("prompt")] public string Prompt { get; init; } = "";
}

/// <summary>
/// The body of <c>POST /tokenize</c> for a rendered prompt: special tokens are added as for a chat request, and the
/// template's own markers are read as the special tokens they are.
/// </summary>
public sealed record LlamaCppTokenizeRequest
{
    /// <summary>The model whose template or tokenizer is asked for; a server that holds several sends the request on by it.</summary>
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("content")] public string Content { get; init; } = "";
    [JsonPropertyName("add_special")] public bool AddSpecial { get; init; } = true;
    [JsonPropertyName("parse_special")] public bool ParseSpecial { get; init; } = true;
}

/// <summary>What <c>POST /tokenize</c> answers: the token ids.</summary>
public sealed record LlamaCppTokenizeAnswer
{
    [JsonPropertyName("tokens")] public List<int> Tokens { get; init; } = [];
}
