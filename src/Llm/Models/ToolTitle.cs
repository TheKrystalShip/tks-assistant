using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// Fills a tool's title pattern from one call's arguments, giving the line a surface shows for the call.
/// <para>
/// <c>{name}</c> stands for the argument <c>name</c>: a string as written (spaces collapsed, cut at
/// <see cref="MaxValue"/> characters), a number or a boolean as its JSON text, an array of those joined
/// with commas. A part in square brackets is optional and is left out whole when an argument it names is
/// absent or empty: <c>Console of {server}[, run {run}]</c>. An argument the pattern names outside any
/// brackets that the call does not carry leaves the call untitled, so a surface names it by its tool.
/// </para>
/// </summary>
public static class ToolTitle
{
    /// <summary>The most characters one argument's value takes in a title.</summary>
    public const int MaxValue = 60;

    /// <summary>The title of a call with <paramref name="arguments"/>; null when there is no pattern or it cannot be filled.</summary>
    public static string? Fill(string? pattern, JsonElement? arguments)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        var title = new StringBuilder();
        var i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == '[')
            {
                var end = pattern.IndexOf(']', i + 1);
                if (end < 0)
                    return null;
                if (Expand(pattern[(i + 1)..end], arguments) is { } optional)
                    title.Append(optional);
                i = end + 1;
                continue;
            }

            var next = pattern.IndexOf('[', i);
            var plain = next < 0 ? pattern[i..] : pattern[i..next];
            if (Expand(plain, arguments) is not { } filled)
                return null;
            title.Append(filled);
            i += plain.Length;
        }

        var text = title.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>The placeholder names <paramref name="pattern"/> holds, in order.</summary>
    public static IReadOnlyList<string> Names(string pattern)
    {
        var names = new List<string>();
        for (var i = pattern.IndexOf('{'); i >= 0; i = pattern.IndexOf('{', i + 1))
        {
            var end = pattern.IndexOf('}', i + 1);
            if (end < 0)
                break;
            names.Add(pattern[(i + 1)..end].Trim());
        }

        return names;
    }

    // A run of text with its placeholders filled; null when a placeholder has no value.
    private static string? Expand(string text, JsonElement? arguments)
    {
        var filled = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var open = text.IndexOf('{', i);
            if (open < 0)
            {
                filled.Append(text, i, text.Length - i);
                break;
            }

            var close = text.IndexOf('}', open + 1);
            if (close < 0)
                return null;
            filled.Append(text, i, open - i);
            if (ValueOf(arguments, text[(open + 1)..close].Trim()) is not { } value)
                return null;
            filled.Append(value);
            i = close + 1;
        }

        return filled.ToString();
    }

    private static string? ValueOf(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args || !args.TryGetProperty(name, out var value))
            return null;

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray()
                .Select(item => item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Number => item.GetRawText(),
                    _ => null,
                })
                .Where(item => !string.IsNullOrWhiteSpace(item))),
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(text))
            return null;

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= MaxValue
            ? collapsed
            : collapsed[..(MaxValue - 1)].TrimEnd() + "…";
    }
}
