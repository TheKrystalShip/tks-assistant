using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a call of a <see cref="DescribedTool"/> sent, read by the kinds its arguments were described with. One the call left
/// out, or sent as null, is null or an empty list.
/// </summary>
public sealed class SentArguments
{
    private readonly IReadOnlyDictionary<string, ToolArgument> _described;
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);

    private SentArguments(IReadOnlyList<ToolArgument> described) =>
        _described = described.ToDictionary(a => a.Name, StringComparer.Ordinal);

    /// <summary>The names of the arguments the call sent.</summary>
    public IReadOnlyCollection<string> Sent => _values.Keys;

    /// <summary>A text, as sent; one of the choices is spelled as described.</summary>
    public string? Text(string name) => Value(name, ToolArgumentKind.Text) as string;

    /// <summary>A number.</summary>
    public double? Number(string name) => Value(name, ToolArgumentKind.Number) as double?;

    /// <summary>Yes or no.</summary>
    public bool? YesNo(string name) => Value(name, ToolArgumentKind.YesNo) as bool?;

    /// <summary>A list of texts.</summary>
    public IReadOnlyList<string> Texts(string name) => Value(name, ToolArgumentKind.Texts) as IReadOnlyList<string> ?? [];

    // Asked for by a name or a kind that was not described, a value would be missing in every call and nobody would know.
    private object? Value(string name, ToolArgumentKind kind) =>
        !_described.TryGetValue(name, out var argument) ? throw new ArgumentException($"There is no argument '{name}'.", nameof(name))
        : argument.Kind != kind ? throw new ArgumentException($"The argument '{name}' is {argument.Kind}, not {kind}.", nameof(name))
        : _values.GetValueOrDefault(name);

    /// <summary>
    /// Reads a call's arguments as leniently as a record's are read: a name in any case, a number written as a text, and what is
    /// not described passed over. A value that cannot be read ends the call with a result that says what the argument takes.
    /// </summary>
    internal static SentArguments Read(IReadOnlyList<ToolArgument> described, JsonElement sent)
    {
        var read = new SentArguments(described);
        foreach (var property in sent.EnumerateObject())
        {
            if (property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                || described.FirstOrDefault(a => string.Equals(a.Name, property.Name, StringComparison.OrdinalIgnoreCase)) is not { } argument)
                continue;
            read._values[argument.Name] = ValueOf(argument, property.Value)
                ?? throw new ToolRefusal($"The argument '{argument.Name}' takes {Takes(argument)}. You sent: {property.Value.GetRawText()}");
        }

        return read;
    }

    private static object? ValueOf(ToolArgument argument, JsonElement value) => argument.Kind switch
    {
        ToolArgumentKind.Text => TextOf(value) is { } text ? Chosen(argument, text) : null,
        ToolArgumentKind.Number => value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => number,
            _ => null,
        },
        ToolArgumentKind.YesNo => value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var yes) => yes,
            _ => null,
        },
        ToolArgumentKind.Texts => ListOf(argument, value),
        _ => throw new InvalidOperationException($"There is no reading of {argument.Kind}."),
    };

    // One text where a list is taken is a list of it.
    private static IReadOnlyList<string>? ListOf(ToolArgument argument, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return TextOf(value) is { } one && Chosen(argument, one) is { } only ? [only] : null;
        var texts = value.EnumerateArray().Select(v => TextOf(v) is { } text ? Chosen(argument, text) : null).OfType<string>().ToList();
        return texts.Count == value.GetArrayLength() ? texts : null;
    }

    private static string? TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static string? Chosen(ToolArgument argument, string text) =>
        argument.Choices.Count == 0 ? text : argument.Choices.FirstOrDefault(c => string.Equals(c, text.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Takes(ToolArgument argument) => argument.Kind switch
    {
        ToolArgumentKind.Number => "a number",
        ToolArgumentKind.YesNo => "true or false",
        ToolArgumentKind.Texts when argument.Choices.Count > 0 => "a list of: " + string.Join(", ", argument.Choices),
        ToolArgumentKind.Texts => "a list of texts",
        _ when argument.Choices.Count > 0 => "one of: " + string.Join(", ", argument.Choices),
        _ => "a text",
    };
}
