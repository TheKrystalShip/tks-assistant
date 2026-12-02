using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Assistant.Suite.Json;

/// <summary>One scalar of a JSON value: where it sits and its text. A string's text is the string; any other scalar's is its JSON.</summary>
/// <param name="Path">The names that lead to it, joined by <c>.</c>; an array's element adds <c>[]</c>, whatever its index.</param>
/// <param name="IsString">Whether the scalar is a string.</param>
/// <param name="Text">The scalar's text.</param>
public sealed record JsonLeaf(string Path, bool IsString, string Text);

/// <summary>
/// A JSON value read as its scalars, by a token reader. Comparing two values leaf by leaf is how a case's expected
/// arguments are held to a call's: each leaf the case names must be among the call's.
/// </summary>
public static class JsonLeaves
{
    private static readonly JsonReaderOptions Options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The scalars of <paramref name="json"/>; none for blank text, an empty object or an empty array.</summary>
    /// <exception cref="JsonException">The text is not JSON.</exception>
    public static IReadOnlyList<JsonLeaf> Of(string json)
    {
        var leaves = new List<JsonLeaf>();
        if (string.IsNullOrWhiteSpace(json))
            return leaves;

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), Options);
        if (reader.Read())
            Walk(ref reader, "", leaves);
        return leaves;
    }

    /// <summary>
    /// Whether every leaf of <paramref name="expected"/> is matched by a leaf of <paramref name="actual"/> at the same
    /// path. Texts compare without regard to case; an expected string that starts with <c>~</c> is a regular expression
    /// the actual text must match, without regard to case.
    /// </summary>
    public static bool Contains(IReadOnlyList<JsonLeaf> actual, IReadOnlyList<JsonLeaf> expected) =>
        expected.All(want => actual.Any(have => have.Path == want.Path && Matches(want, have)));

    private static bool Matches(JsonLeaf want, JsonLeaf have) =>
        want.IsString && want.Text.StartsWith('~')
            ? Regex.IsMatch(have.Text, want.Text[1..], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : string.Equals(want.Text, have.Text, StringComparison.OrdinalIgnoreCase);

    private static void Walk(ref Utf8JsonReader reader, string path, List<JsonLeaf> leaves)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = reader.GetString()!;
                    reader.Read();
                    Walk(ref reader, path.Length == 0 ? name : path + "." + name, leaves);
                }

                break;

            case JsonTokenType.StartArray:
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    Walk(ref reader, path + "[]", leaves);
                break;

            case JsonTokenType.String:
                leaves.Add(new JsonLeaf(path, true, reader.GetString()!));
                break;

            case JsonTokenType.Number:
                leaves.Add(new JsonLeaf(path, false, Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan)));
                break;

            case JsonTokenType.True:
                leaves.Add(new JsonLeaf(path, false, "true"));
                break;

            case JsonTokenType.False:
                leaves.Add(new JsonLeaf(path, false, "false"));
                break;

            case JsonTokenType.Null:
                leaves.Add(new JsonLeaf(path, false, "null"));
                break;
        }
    }

    /// <summary>The leaf named <paramref name="path"/> that is a string, or empty.</summary>
    public static string StringAt(IReadOnlyList<JsonLeaf> leaves, string path) =>
        leaves.FirstOrDefault(l => l.Path == path && l.IsString)?.Text ?? "";
}
