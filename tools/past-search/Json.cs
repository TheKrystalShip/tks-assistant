using System.Text.Json.Serialization;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>A turn a way found for a question, best first.</summary>
/// <param name="Score">What the way's threshold is held against: the cosine for the engine, a reranker's own score; 1 for a pick of a model.</param>
internal sealed record Found(string Turn, double Score, string? By = null);

/// <summary>What a way did with one question.</summary>
internal sealed record Row(string Id, IReadOnlyList<Found> Found)
{
    public double Seconds { get; init; }

    /// <summary>Tokens the model read for it, and how many of these it still held from the request before.</summary>
    public int? Read { get; init; }

    public int? Held { get; init; }

    public int? Written { get; init; }

    /// <summary>How long the server says it read and wrote, without the way there and back.</summary>
    public double? ReadSeconds { get; init; }

    public double? WriteSeconds { get; init; }

    /// <summary>What the model wrote, and the searches it asked for.</summary>
    public string? Raw { get; init; }

    public IReadOnlyList<string>? Searches { get; init; }

    /// <summary>The answer a person would get, where the run goes as far as one.</summary>
    public string? Answer { get; init; }
}

/// <summary>One way over the whole set.</summary>
internal sealed record Run(string Way, string What, IReadOnlyList<Row> Rows);

internal sealed record EmbeddingRequest(IReadOnlyList<string> Input, string Model);

internal sealed record EmbeddingAnswer(IReadOnlyList<EmbeddingItem> Data);

internal sealed record EmbeddingItem(int Index, float[] Embedding);

internal sealed record RerankRequest(string Query, IReadOnlyList<string> Documents);

internal sealed record RerankAnswer(IReadOnlyList<RerankItem> Results, RerankUsage? Usage);

internal sealed record RerankItem(int Index, double RelevanceScore);

internal sealed record RerankUsage(int PromptTokens);

internal sealed record TokenizeRequest(string Content, bool ParseSpecial, string Model = "gemma4-12b");

internal sealed record TokenizeAnswer(IReadOnlyList<int> Tokens);

internal sealed record ChatRequest(IReadOnlyList<ChatMessage> Messages, double Temperature, double TopP, int TopK, int MaxTokens)
{
    /// <summary>The chat model's name at the model server. A server of one model reads past it.</summary>
    public string Model { get; init; } = "gemma4-12b";

    public IReadOnlyList<ChatTool>? Tools { get; init; }

    public string? ToolChoice { get; init; }

    public Dictionary<string, bool> ChatTemplateKwargs { get; init; } = new() { ["enable_thinking"] = false };

    public Dictionary<string, double>? LogitBias { get; init; }

    /// <summary>What the server draws its numbers from; without one, its own.</summary>
    public int? Seed { get; init; } = Server.Seed;
}

internal sealed record ChatMessage(string Role, string? Content)
{
    public IReadOnlyList<ChatCall>? ToolCalls { get; init; }

    public string? ToolCallId { get; init; }
}

internal sealed record ChatCall(string Id, ChatFunctionCall Function, string Type = "function");

internal sealed record ChatFunctionCall(string Name, string Arguments);

internal sealed record ChatTool(ChatFunction Function, string Type = "function");

internal sealed record ChatFunction(string Name, string Description, ChatSchema Parameters);

internal sealed record ChatSchema(Dictionary<string, ChatProperty> Properties, IReadOnlyList<string> Required, string Type = "object");

internal sealed record ChatProperty(string Type, string Description);

internal sealed record ChatAnswer(IReadOnlyList<ChatChoice> Choices, ChatTimings? Timings);

internal sealed record ChatChoice(ChatMessage Message, string? FinishReason);

internal sealed record ChatTimings(int CacheN, int PromptN, double PromptMs, int PredictedN, double PredictedMs);

/// <summary>The arguments of a search a model asks for.</summary>
internal sealed record SearchArguments(string? Query, string? From, string? To);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<Question>))]
[JsonSerializable(typeof(List<Ordinary>))]
[JsonSerializable(typeof(Run))]
[JsonSerializable(typeof(Dictionary<string, float[]>))]
[JsonSerializable(typeof(EmbeddingRequest))]
[JsonSerializable(typeof(EmbeddingAnswer))]
[JsonSerializable(typeof(RerankRequest))]
[JsonSerializable(typeof(RerankAnswer))]
[JsonSerializable(typeof(TokenizeRequest))]
[JsonSerializable(typeof(TokenizeAnswer))]
[JsonSerializable(typeof(ChatRequest))]
[JsonSerializable(typeof(ChatAnswer))]
[JsonSerializable(typeof(SearchArguments))]
internal sealed partial class Json : JsonSerializerContext;
