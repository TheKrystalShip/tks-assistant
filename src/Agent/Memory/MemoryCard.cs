using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Memory;

/// <summary>
/// What a memory tool changed, as the card its result carries to a surface (never to the model): the
/// memory written or forgotten, so the person sees it happen in the conversation and can correct it.
/// <c>kind</c> is <c>memory</c>, the field every surface reads a card by.
/// </summary>
public sealed record MemoryCard
{
    /// <summary>The value a surface tells this card apart by.</summary>
    public string Kind { get; init; } = "memory";

    /// <summary><c>remembered</c>, <c>added</c> or <c>forgotten</c>.</summary>
    public required string Action { get; init; }

    public required string Key { get; init; }

    /// <summary>The memory's one line, as written or as it stood before it was forgotten.</summary>
    public required string Summary { get; init; }

    public const string Remembered = "remembered";
    /// <summary>Something was added to an entry that stood before.</summary>
    public const string Added = "added";
    public const string Forgotten = "forgotten";

    /// <summary>The card of a memory tool's stored result; null when it is another tool's.</summary>
    public static MemoryCard? Read(JsonElement card)
    {
        try
        {
            return card.Deserialize(MemoryCardJsonContext.Default.MemoryCard) is { Kind: "memory" } read ? read : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A tool's result carrying this card: <paramref name="text"/> for the model, the card for the surface. For a
    /// tool of the harness's that writes what the assistant knows of a person beside the memory tools.
    /// </summary>
    public static Llm.Models.ToolOutput Result(string text, string action, string key, string summary) =>
        Llm.Models.ToolOutput.Card(
            text, new MemoryCard { Action = action, Key = key, Summary = summary }, MemoryCardJsonContext.Default.MemoryCard);
}

/// <summary>The serializer for <see cref="MemoryCard"/>; generated, so it holds under an ahead-of-time build.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MemoryCard))]
internal sealed partial class MemoryCardJsonContext : JsonSerializerContext;
