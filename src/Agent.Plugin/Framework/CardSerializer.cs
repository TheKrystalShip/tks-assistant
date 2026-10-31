using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Writes a plugin's typed cards as JSON through the source-generated contexts it registered, so a card
/// needs no reflection.
/// </summary>
public sealed class CardSerializer(IEnumerable<JsonSerializerContext> contexts)
{
    private readonly JsonSerializerContext[] _contexts = [.. contexts];

    /// <summary>Reads a record written by <see cref="Serialize"/> back; null when the JSON is null.</summary>
    /// <exception cref="InvalidOperationException">No registered context knows the type.</exception>
    /// <exception cref="JsonException">The JSON is not a <typeparamref name="T"/>.</exception>
    public T? Deserialize<T>(JsonElement json) where T : class
    {
        foreach (var context in _contexts)
            if (context.GetTypeInfo(typeof(T)) is System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
                return JsonSerializer.Deserialize(json, info);

        throw new InvalidOperationException(
            $"The type {typeof(T).Name} is not in any JSON context registered with Cards(...); add [JsonSerializable(typeof({typeof(T).Name}))].");
    }

    /// <exception cref="InvalidOperationException">No registered context knows the card's type.</exception>
    public JsonElement Serialize(object card)
    {
        var type = card.GetType();
        foreach (var context in _contexts)
            if (context.GetTypeInfo(type) is { } info)
                return JsonSerializer.SerializeToElement(card, info);

        throw new InvalidOperationException(
            $"The card type {type.Name} is not in any JSON context registered with Cards(...); add [JsonSerializable(typeof({type.Name}))].");
    }
}

internal sealed record CardContext(JsonSerializerContext Context);
