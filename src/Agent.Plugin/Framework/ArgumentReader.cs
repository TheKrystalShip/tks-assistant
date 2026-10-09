using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Reads the arguments a model wrote with the leniency a model needs: a number written as a string is
/// read as a number, a blank string is absent, an enum matches without regard to case, spacing or
/// punctuation, a list may be one comma-separated string, and a name matches however it is cased.
/// The first argument that cannot be read stops reading and <see cref="Error"/> names it and what it takes.
/// The generator's reader calls this; a plugin does not.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ArgumentReader(JsonElement arguments)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>The items of a list read as one type, converted to another.</summary>
    public static List<TOut> Map<TIn, TOut>(List<TIn> items, Func<TIn, TOut> convert)
    {
        var mapped = new List<TOut>(items.Count);
        foreach (var item in items)
            mapped.Add(convert(item));
        return mapped;
    }

    /// <summary>The sentence naming the argument that could not be read; null while every one has been.</summary>
    public string? Error { get; private set; }

    /// <summary>Whether an argument could not be read.</summary>
    public bool Failed => Error is not null;

    /// <summary>A string; trimmed, and null when absent or blank unless <paramref name="verbatim"/>.</summary>
    public string? Text(string name, bool required, string? description, bool verbatim)
    {
        var token = Token(name, verbatim);
        if (token is null && required && !Failed)
            Missing(name, description, "text");
        return token;
    }

    /// <summary>A list of strings: an array, or one string with commas.</summary>
    public List<string>? Texts(string name, bool required, string? description) =>
        ListOf(name, required, description, "a list of text", token => token);

    /// <summary>A whole number inside <paramref name="min"/> and <paramref name="max"/>.</summary>
    public long? Whole(string name, bool required, string? description, long min, long max)
    {
        var token = Token(name, false);
        if (token is null)
        {
            if (required && !Failed)
                Missing(name, description, Phrase(min, max));
            return null;
        }

        return ParseWhole(name, token, min, max);
    }

    /// <summary>A list of whole numbers inside <paramref name="min"/> and <paramref name="max"/>.</summary>
    public List<long>? Wholes(string name, bool required, string? description, long min, long max) =>
        ListOf(name, required, description, "a list of whole numbers", token => ParseWhole(name, token, min, max));

    /// <summary>A number inside <paramref name="min"/> and <paramref name="max"/>.</summary>
    public double? Real(string name, bool required, string? description, double min, double max)
    {
        var token = Token(name, false);
        if (token is null)
        {
            if (required && !Failed)
                Missing(name, description, Phrase(min, max));
            return null;
        }

        return ParseReal(name, token, min, max);
    }

    /// <summary>A list of numbers inside <paramref name="min"/> and <paramref name="max"/>.</summary>
    public List<double>? Reals(string name, bool required, string? description, double min, double max) =>
        ListOf(name, required, description, "a list of numbers", token => ParseReal(name, token, min, max));

    /// <summary>
    /// An object of text values: each key and value trimmed, a blank value left out, a number or boolean
    /// written out as its text and a null skipped.
    /// </summary>
    public Dictionary<string, string>? TextMap(string name, bool required, string? description)
    {
        if (Failed || !Find(name, out var value))
        {
            if (required && !Failed)
                Missing(name, description, "an object of text values");
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            Fail($"{name} takes an object of text values; got {Describe(value)}.");
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateObject())
        {
            string? text;
            switch (entry.Value.ValueKind)
            {
                case JsonValueKind.String:
                    text = entry.Value.GetString();
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    text = entry.Value.GetRawText();
                    break;
                case JsonValueKind.Null:
                    continue;
                default:
                    Fail($"{name} takes an object of text values; '{entry.Name}' is {Describe(entry.Value)}.");
                    return null;
            }

            if (entry.Name.Trim() is { Length: > 0 } key && text?.Trim() is { Length: > 0 } trimmed)
                map[key] = trimmed;
        }

        return map;
    }

    /// <summary>A boolean: <c>true</c> or <c>false</c>, written as a boolean or as text.</summary>
    public bool? Flag(string name, bool required, string? description)
    {
        var token = Token(name, false);
        if (token is null)
        {
            if (required && !Failed)
                Missing(name, description, "true or false");
            return null;
        }

        return ParseFlag(name, token);
    }

    /// <summary>The index in <paramref name="wire"/> of the value written, matched without regard to case, spacing or punctuation.</summary>
    public int? Choice(string name, bool required, string? description, string[] wire)
    {
        var token = Token(name, false);
        if (token is null)
        {
            if (required && !Failed)
                Missing(name, description, OneOf(wire));
            return null;
        }

        return ParseChoice(name, token, wire);
    }

    /// <summary>A list of indices in <paramref name="wire"/>.</summary>
    public List<int>? Choices(string name, bool required, string? description, string[] wire) =>
        ListOf(name, required, description, "a list of values", token => ParseChoice(name, token, wire));

    /// <summary>The argument as text: a string, or a number or boolean written out; null when absent.</summary>
    private string? Token(string name, bool verbatim)
    {
        if (Failed || !Find(name, out var value))
            return null;

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString() ?? "";
                if (verbatim)
                    return text;
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.GetRawText();
            default:
                Fail($"{name} takes a single value; got {Describe(value)}.");
                return null;
        }
    }

    private List<T>? ListOf<T>(string name, bool required, string? description, string phrase, Func<string, T?> parse)
        where T : struct
    {
        var tokens = Tokens(name);
        if (tokens is null)
        {
            if (required && !Failed)
                Missing(name, description, phrase);
            return null;
        }

        var items = new List<T>();
        foreach (var token in tokens)
        {
            if (parse(token) is not { } item)
                return null;
            items.Add(item);
        }

        return items;
    }

    private List<string>? ListOf(string name, bool required, string? description, string phrase, Func<string, string?> parse)
    {
        var tokens = Tokens(name);
        if (tokens is null)
        {
            if (required && !Failed)
                Missing(name, description, phrase);
            return null;
        }

        return tokens;
    }

    private List<string>? Tokens(string name)
    {
        if (Failed || !Find(name, out var value))
            return null;

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                var items = new List<string>();
                foreach (var element in value.EnumerateArray())
                {
                    switch (element.ValueKind)
                    {
                        case JsonValueKind.String:
                            if (element.GetString()?.Trim() is { Length: > 0 } text)
                                items.Add(text);
                            break;
                        case JsonValueKind.Number:
                        case JsonValueKind.True:
                        case JsonValueKind.False:
                            items.Add(element.GetRawText());
                            break;
                        case JsonValueKind.Null:
                            break;
                        default:
                            Fail($"{name} takes a list of values; an item of it is {Describe(element)}.");
                            return null;
                    }
                }

                return items;
            case JsonValueKind.String:
                return [.. (value.GetString() ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return [value.GetRawText()];
            default:
                Fail($"{name} takes a list of values; got {Describe(value)}.");
                return null;
        }
    }

    private long? ParseWhole(string name, string token, long min, long max)
    {
        long number;
        if (!long.TryParse(token, NumberStyles.Integer, Invariant, out number))
        {
            // A model writes 5.0 for 5.
            if (!double.TryParse(token, NumberStyles.Float, Invariant, out var real)
                || double.IsNaN(real) || real != Math.Floor(real) || Math.Abs(real) > long.MaxValue)
            {
                Fail($"{name} takes {Phrase(min, max)}; got '{token}'.");
                return null;
            }

            number = (long)real;
        }

        if (number < min || number > max)
        {
            Fail($"{name} takes {Phrase(min, max)}; got '{token}'.");
            return null;
        }

        return number;
    }

    private double? ParseReal(string name, string token, double min, double max)
    {
        if (!double.TryParse(token, NumberStyles.Float, Invariant, out var number)
            || !double.IsFinite(number) || number < min || number > max)
        {
            Fail($"{name} takes {Phrase(min, max)}; got '{token}'.");
            return null;
        }

        return number;
    }

    private bool? ParseFlag(string name, string token)
    {
        switch (token.ToLowerInvariant())
        {
            case "true" or "yes":
                return true;
            case "false" or "no":
                return false;
            default:
                Fail($"{name} takes true or false; got '{token}'.");
                return null;
        }
    }

    private int? ParseChoice(string name, string token, string[] wire)
    {
        var wanted = Normal(token);
        for (var i = 0; i < wire.Length; i++)
            if (Normal(wire[i]) == wanted)
                return i;

        Fail($"{name} is '{token}'; it has to be one of {string.Join(", ", wire)}.");
        return null;
    }

    private bool Find(string name, out JsonElement value)
    {
        value = default;
        if (arguments.ValueKind != JsonValueKind.Object)
            return false;

        var wanted = Normal(name);
        foreach (var property in arguments.EnumerateObject())
        {
            if (property.Name == name || Normal(property.Name) == wanted)
            {
                value = property.Value;
                return value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined;
            }
        }

        return false;
    }

    private void Missing(string name, string? description, string phrase) =>
        Fail(string.IsNullOrWhiteSpace(description)
            ? $"{name} is required: it takes {phrase}."
            : $"{name} is required: {description.Trim()}");

    private void Fail(string error) => Error ??= error;

    private static string Phrase(long min, long max) => (min, max) switch
    {
        (long.MinValue or int.MinValue, long.MaxValue or int.MaxValue) => "a whole number",
        (_, long.MaxValue or int.MaxValue) => $"a whole number of at least {min}",
        (long.MinValue or int.MinValue, _) => $"a whole number of at most {max}",
        _ => $"a whole number from {min} to {max}",
    };

    private static string Phrase(double min, double max) =>
        (double.IsNegativeInfinity(min) || min <= double.MinValue, double.IsPositiveInfinity(max) || max >= double.MaxValue) switch
        {
            (true, true) => "a number",
            (false, true) => $"a number of at least {min.ToString(Invariant)}",
            (true, false) => $"a number of at most {max.ToString(Invariant)}",
            _ => $"a number from {min.ToString(Invariant)} to {max.ToString(Invariant)}",
        };

    private static string OneOf(string[] wire) => $"one of {string.Join(", ", wire)}";

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => "a list",
        JsonValueKind.Object => "an object",
        _ => value.GetRawText(),
    };

    private static string Normal(string text)
    {
        Span<char> kept = stackalloc char[Math.Min(text.Length, 128)];
        var length = 0;
        foreach (var c in text)
        {
            if (c is '_' or '-' or ' ')
                continue;
            if (length == kept.Length)
                return text.ToLowerInvariant();
            kept[length++] = char.ToLowerInvariant(c);
        }

        return new string(kept[..length]);
    }
}
