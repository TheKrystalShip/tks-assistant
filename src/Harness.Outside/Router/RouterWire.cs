using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;

namespace TheKrystalShip.Harness.Outside.Router;

// What is sent to OpenRouter and read of it, with the fields that are used. Its requests are written as OpenAI's are, so a message's content and a
// call are those of the model server's client.

internal sealed record RouterData<T>(T? Data);

/// <summary>A model as OpenRouter lists it for the account.</summary>
/// <param name="Created">When it came, in seconds since 1970.</param>
internal sealed record RouterModel(
    string Id, string? Name, long Created, int? ContextLength, RouterShape? Architecture, RouterPrice? Pricing, IReadOnlyList<string>? SupportedParameters, RouterReasons? Reasoning)
{
    [JsonIgnore]
    public bool Free => Pricing is { Prompt: { } read, Completion: { } write } && RouterPrice.Of(read) == 0 && RouterPrice.Of(write) == 0;
}

internal sealed record RouterShape(IReadOnlyList<string>? InputModalities, IReadOnlyList<string>? OutputModalities);

/// <summary>Dollars for a token, as texts. Negative where it depends on what the request comes to.</summary>
internal sealed record RouterPrice(string? Prompt, string? Completion)
{
    public static decimal? Of(string? dollars) =>
        decimal.TryParse(dollars, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var price) && price >= 0 ? price : null;
}

/// <summary>How it reasons; null for one that does not.</summary>
/// <param name="Mandatory">It cannot be switched off.</param>
internal sealed record RouterReasons(bool? Mandatory, IReadOnlyList<string>? SupportedEfforts, string? DefaultEffort);

/// <param name="LimitRemaining">What this key may still spend, in dollars; null without a limit of its own.</param>
internal sealed record RouterKey(decimal? LimitRemaining, RouterFree? FreeModelDailyRequests);

/// <summary>The requests to free models in the day that runs, by the clock of UTC.</summary>
internal sealed record RouterFree(int Used, int Limit, int Remaining);

/// <summary>In dollars.</summary>
internal sealed record RouterCredits(decimal TotalCredits, decimal TotalUsage);

internal sealed record RouterRequest(
    string Model, bool Stream, IReadOnlyList<RouterMessage> Messages, IReadOnlyList<ToolFunctionPayload>? Tools, string? ToolChoice, int? MaxTokens, double? Temperature, RouterEffort? Reasoning)
{
    public LlamaCppStreamOptions? StreamOptions => Stream ? new() : null;
}

/// <param name="Effort">How hard it reasons; null with <paramref name="Enabled"/>.</param>
internal sealed record RouterEffort(string? Effort = null, bool? Enabled = null);

/// <param name="ReasoningDetails">What it thought before the calls of this message, given back as it came: some models refuse the results of a call without it.</param>
internal sealed record RouterMessage(string Role, LlamaCppContent Content, IReadOnlyList<LlamaCppToolCall>? ToolCalls, string? ToolCallId, IReadOnlyList<RouterThought>? ReasoningDetails);

/// <summary>A piece of what a model thought, by its maker's own kind. What is encrypted or signed is only handed back.</summary>
internal sealed record RouterThought(string? Type, string? Text, string? Summary, string? Data, string? Signature, string? Id, string? Format, int? Index)
{
    /// <summary>The pieces of a stream, joined to the parts they are of.</summary>
    public static IReadOnlyList<RouterThought> Join(IEnumerable<RouterThought> pieces)
    {
        var joined = new List<RouterThought>();
        foreach (var piece in pieces)
        {
            if (joined is [.., var last] && last.Type == piece.Type && last.Index == piece.Index && piece.Data is null && last.Data is null)
            {
                joined[^1] = last with
                {
                    Text = last.Text is null && piece.Text is null ? null : last.Text + piece.Text, Summary = last.Summary is null && piece.Summary is null ? null : last.Summary + piece.Summary,
                    Signature = piece.Signature ?? last.Signature, Id = piece.Id ?? last.Id, Format = piece.Format ?? last.Format,
                };
                continue;
            }

            joined.Add(piece);
        }

        return joined;
    }
}

internal sealed record RouterChunk(IReadOnlyList<RouterChoice>? Choices, RouterUsage? Usage, RouterError? Error);

internal sealed record RouterChoice(RouterDelta? Delta, string? FinishReason, RouterError? Error);

internal sealed record RouterDelta(string? Content, string? Reasoning, IReadOnlyList<RouterThought>? ReasoningDetails, IReadOnlyList<RouterCall>? ToolCalls);

internal sealed record RouterCall(int? Index, string? Id, RouterFunction? Function);

internal sealed record RouterFunction(string? Name, string? Arguments);

internal sealed record RouterUsage(int PromptTokens, int CompletionTokens, RouterCached? PromptTokensDetails);

internal sealed record RouterCached(int? CachedTokens);

internal sealed record RouterRefusal(RouterError? Error);

/// <param name="Code">As HTTP has them.</param>
internal sealed record RouterError([property: JsonConverter(typeof(CodeValue))] int? Code, string? Message, RouterErrorMore? Metadata);

/// <param name="ProviderName">Who runs the model, where the refusal is theirs and not OpenRouter's.</param>
internal sealed record RouterErrorMore(string? ProviderName);

/// <summary>A code is a number, or a word where whoever runs the model has words for them.</summary>
internal sealed class CodeValue : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var code))
            return code;
        if (reader.TokenType == JsonTokenType.String && int.TryParse(reader.GetString(), out code))
            return code;
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options) => throw new NotSupportedException();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RouterData<IReadOnlyList<RouterModel>>), TypeInfoPropertyName = "Models")]
[JsonSerializable(typeof(RouterData<RouterKey>), TypeInfoPropertyName = "Key")]
[JsonSerializable(typeof(RouterData<RouterCredits>), TypeInfoPropertyName = "Credits")]
[JsonSerializable(typeof(RouterRequest))]
[JsonSerializable(typeof(RouterChunk))]
[JsonSerializable(typeof(RouterRefusal))]
internal sealed partial class RouterJson : JsonSerializerContext;
