using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A tool invocation requested by the model. <see cref="Arguments"/> is the JSON object the model
/// sent, untouched; the accessors read one argument at a time and coerce it, so a tool that wants a
/// string, a number or a flag asks for that and stays a few lines long.
/// </summary>
/// <param name="Name">The tool the model picked.</param>
/// <param name="Arguments">The arguments, as a JSON object (see <see cref="ToolArguments"/>).</param>
/// <param name="Id">
/// The id the backend gave the call, when it gives one. A result is paired with its call by this id
/// where both carry one, and by tool name otherwise.
/// </param>
public sealed record LlmToolCall(Tool Name, JsonElement Arguments, string? Id = null)
{
    /// <summary>A call whose arguments are all strings, for code that writes one out by hand.</summary>
    public static LlmToolCall Create(
        Tool name, IReadOnlyDictionary<string, string?>? arguments = null, string? id = null) =>
        new(name, arguments is null ? ToolArguments.Empty : ToolArguments.From(arguments), id);

    /// <summary>Whether the call passed an argument called <paramref name="key"/>.</summary>
    public bool Has(string key) => TryGet(key, out _);

    /// <summary>
    /// The argument as text, or null when it is absent or null. A number or boolean reads as its JSON
    /// spelling.
    /// </summary>
    public string? GetString(string key) =>
        TryGet(key, out var value) ? ToolArguments.ValueToString(value) : null;

    /// <summary>The argument as an integer, from a JSON number or a numeric string; null otherwise.</summary>
    public int? GetInt(string key)
    {
        if (!TryGet(key, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>The argument as a flag, from a JSON boolean or the text <c>true</c>/<c>false</c>; null otherwise.</summary>
    public bool? GetBool(string key)
    {
        if (!TryGet(key, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>The argument as text. Same as <see cref="GetString"/>.</summary>
    public string? Arg(string key) => GetString(key);

    /// <summary>Every argument as name and coerced text, in the order the model sent them.</summary>
    public IEnumerable<KeyValuePair<string, string?>> ArgumentPairs() => ToolArguments.Pairs(Arguments);

    private bool TryGet(string key, out JsonElement value)
    {
        value = default;
        return Arguments.ValueKind == JsonValueKind.Object
            && Arguments.TryGetProperty(key, out value)
            && value.ValueKind != JsonValueKind.Null;
    }
}
