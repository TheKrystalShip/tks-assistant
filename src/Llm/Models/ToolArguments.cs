using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// Builds and reads the JSON object a tool call carries as its arguments. An arguments value is always
/// a detached <see cref="JsonElement"/> of kind <see cref="JsonValueKind.Object"/>: a payload that is
/// blank, malformed, or not an object reads as <see cref="Empty"/>, which is also how a truncated
/// streamed fragment sequence degrades.
/// </summary>
public static class ToolArguments
{
    /// <summary>The arguments of a call that passed none: <c>{}</c>.</summary>
    public static JsonElement Empty { get; } = Parse("{}");

    /// <summary>
    /// Arguments from a raw JSON string that should hold an object. Blank, malformed, and non-object
    /// text all read as <see cref="Empty"/>.
    /// </summary>
    public static JsonElement Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Empty;

        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    /// <summary>
    /// Arguments from a payload that is either a JSON object or a JSON string containing one. Ollama
    /// emits the object form; the OpenAI wire format always uses the string form.
    /// </summary>
    public static JsonElement FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.Clone(),
        JsonValueKind.String => Parse(element.GetString()),
        _ => Empty,
    };

    /// <summary>Arguments whose every value is a string (or null), in the order given.</summary>
    public static JsonElement From(IEnumerable<KeyValuePair<string, string?>> values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
            {
                if (value is null)
                    writer.WriteNull(name);
                else
                    writer.WriteString(name, value);
            }
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Arguments for <paramref name="pairs"/>, for a call written out in code.</summary>
    public static JsonElement Of(params (string Name, string? Value)[] pairs) =>
        From(pairs.Select(p => new KeyValuePair<string, string?>(p.Name, p.Value)));

    /// <summary>
    /// The text of <paramref name="arguments"/> as it travels on a wire. A value that is not an object
    /// is sent as <c>{}</c>, never as a malformed body.
    /// </summary>
    public static string Raw(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object ? arguments.GetRawText() : "{}";

    /// <summary>
    /// A value coerced to text: a string as itself, a number or boolean as its JSON spelling, null as
    /// null. A model that emits <c>{"port": 27015}</c> reaches a tool as <c>"27015"</c> whichever
    /// server relayed it.
    /// </summary>
    public static string? ValueToString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => element.GetRawText(),
    };

    /// <summary>
    /// Each top-level argument as name and coerced text, in the order the call carried them. Empty when
    /// <paramref name="arguments"/> is not an object.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string?>> Pairs(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var property in arguments.EnumerateObject())
            yield return new(property.Name, ValueToString(property.Value));
    }
}
