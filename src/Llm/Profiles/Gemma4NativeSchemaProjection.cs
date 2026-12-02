using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// Writes a tool schema in the part of JSON Schema that Gemma 4's chat template reads. The template renders a type only
/// when it is one name, writes <c>enum</c> only on a STRING, marks an optional value with <c>nullable</c>, renders
/// <c>anyOf</c> as an empty type, and drops <c>default</c>, bounds, <c>pattern</c> and <c>format</c>. So, in the schema
/// and through every property and array item:
/// <list type="bullet">
/// <item>a type list of one type, with or without null, becomes that type, and <c>"nullable": true</c> when null was in it;</item>
/// <item>an enum loses its null entry;</item>
/// <item>an <c>anyOf</c> or <c>oneOf</c> of one schema and null becomes that schema, nullable; any other is left whole;</item>
/// <item>a non-null <c>default</c>, the numeric, length and item-count bounds, <c>pattern</c> and <c>format</c> become
/// short sentences at the end of the description, and the keywords themselves are removed.</item>
/// </list>
/// <c>required</c> and every other keyword are kept as declared.
/// </summary>
public sealed class Gemma4NativeSchemaProjection : ISchemaProjection
{
    /// <summary>The projection's name.</summary>
    public const string ProjectionName = "gemma4-native";

    public static Gemma4NativeSchemaProjection Instance { get; } = new();

    public string Name => ProjectionName;

    private static readonly string[] Alternatives = ["anyOf", "oneOf"];

    /// <summary>The keywords the template drops, written into the description instead.</summary>
    private static readonly HashSet<string> Described = new(StringComparer.Ordinal)
    {
        "default", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum",
        "pattern", "format", "minLength", "maxLength", "minItems", "maxItems",
    };

    public JsonElement Project(JsonElement schema)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteSchema(writer, schema);

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteSchema(Utf8JsonWriter writer, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            schema.WriteTo(writer);
            return;
        }

        var members = schema.EnumerateObject().Select(p => (p.Name, p.Value)).ToList();
        var nullable = Collapse(members);

        if (Find(members, "nullable") is { } declared)
        {
            nullable |= declared.ValueKind == JsonValueKind.True;
            members.RemoveAll(m => m.Name == "nullable");
        }

        var notes = Notes(members);
        members.RemoveAll(m => Described.Contains(m.Name));

        writer.WriteStartObject();
        if (notes.Count > 0 && Find(members, "description") is null)
            writer.WriteString("description", string.Join(' ', notes));

        foreach (var (name, value) in members)
        {
            switch (name)
            {
                case "type" when value.ValueKind == JsonValueKind.Array && SingleType(value) is { } single:
                    writer.WriteString("type", single);
                    nullable |= value.EnumerateArray().Any(IsNullName);
                    break;
                case "enum" when value.ValueKind == JsonValueKind.Array:
                    writer.WriteStartArray("enum");
                    foreach (var entry in value.EnumerateArray().Where(e => e.ValueKind != JsonValueKind.Null))
                        entry.WriteTo(writer);
                    writer.WriteEndArray();
                    continue;
                case "description" when value.ValueKind == JsonValueKind.String:
                    writer.WriteString("description", Sentences(value.GetString()!, notes));
                    continue;
                case "properties" when value.ValueKind == JsonValueKind.Object:
                    writer.WriteStartObject("properties");
                    foreach (var property in value.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        WriteSchema(writer, property.Value);
                    }
                    writer.WriteEndObject();
                    continue;
                case "items" when value.ValueKind == JsonValueKind.Object:
                    writer.WritePropertyName("items");
                    WriteSchema(writer, value);
                    continue;
                default:
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                    break;
            }

            if (name == "type" && nullable)
                writer.WriteBoolean("nullable", true);
        }

        if (nullable && Find(members, "type") is null)
            writer.WriteBoolean("nullable", true);

        writer.WriteEndObject();
    }

    /// <summary>
    /// Replaces an <c>anyOf</c> or <c>oneOf</c> of one schema and null with that schema's keywords, at its place, the
    /// outer keywords winning where both declare one. True when one was replaced.
    /// </summary>
    private static bool Collapse(List<(string Name, JsonElement Value)> members)
    {
        var collapsed = false;
        foreach (var keyword in Alternatives)
        {
            var at = members.FindIndex(m => m.Name == keyword);
            if (at < 0 || members[at].Value.ValueKind != JsonValueKind.Array)
                continue;

            var branches = members[at].Value.EnumerateArray().ToList();
            var others = branches.Where(b => !IsNullSchema(b)).ToList();
            if (others.Count != 1 || others.Count == branches.Count || others[0].ValueKind != JsonValueKind.Object)
                continue;

            members.RemoveAt(at);
            var taken = others[0].EnumerateObject()
                .Where(p => !members.Any(m => m.Name == p.Name))
                .Select(p => (p.Name, p.Value));
            members.InsertRange(at, taken);
            collapsed = true;
        }

        return collapsed;
    }

    /// <summary>The sentences that say what the described keywords say, in the order the model reads them best.</summary>
    private static List<string> Notes(List<(string Name, JsonElement Value)> members)
    {
        var notes = new List<string>();

        if (Find(members, "format") is { ValueKind: JsonValueKind.String } format)
            notes.Add($"Format: {format.GetString()}.");
        if (Find(members, "pattern") is { ValueKind: JsonValueKind.String } pattern)
            notes.Add($"Matches the pattern {pattern.GetString()}.");

        var lower = Find(members, "minimum");
        var upper = Find(members, "maximum");
        var lowerExclusive = false;
        var upperExclusive = false;
        switch (Find(members, "exclusiveMinimum"))
        {
            case { ValueKind: JsonValueKind.Number } bound: lower = bound; lowerExclusive = true; break;
            case { ValueKind: JsonValueKind.True }: lowerExclusive = true; break;
        }
        switch (Find(members, "exclusiveMaximum"))
        {
            case { ValueKind: JsonValueKind.Number } bound: upper = bound; upperExclusive = true; break;
            case { ValueKind: JsonValueKind.True }: upperExclusive = true; break;
        }

        AddRange(notes, lower, lowerExclusive, upper, upperExclusive, null, null);
        AddRange(notes, Find(members, "minLength"), false, Find(members, "maxLength"), false, "character", "characters");
        AddRange(notes, Find(members, "minItems"), false, Find(members, "maxItems"), false, "item", "items");

        if (Find(members, "default") is { } value && value.ValueKind != JsonValueKind.Null)
            notes.Add($"Default: {Written(value)}.");

        return notes;
    }

    /// <summary>
    /// One sentence for a pair of bounds: "From 1 to 50.", "At least 1.", "Greater than 0 and at most 1.". A bound at a
    /// numeric type's own limit, as <c>[Range(1, int.MaxValue)]</c> writes, leaves that side open.
    /// </summary>
    private static void AddRange(
        List<string> notes, JsonElement? lower, bool lowerExclusive, JsonElement? upper, bool upperExclusive, string? one, string? many)
    {
        var low = lower is { ValueKind: JsonValueKind.Number } l && !AtTypeLimit(l) ? l.GetRawText() : null;
        var high = upper is { ValueKind: JsonValueKind.Number } h && !AtTypeLimit(h) ? h.GetRawText() : null;
        if (low is null && high is null)
            return;

        string Unit(string last) => one is null ? "" : " " + (last == "1" ? one : many);

        if (low is not null && high is not null)
        {
            if (!lowerExclusive && !upperExclusive)
                notes.Add(low == high ? $"Exactly {high}{Unit(high)}." : $"From {low} to {high}{Unit(high)}.");
            else
                notes.Add($"{(lowerExclusive ? "Greater than" : "At least")} {low} and {(upperExclusive ? "less than" : "at most")} {high}{Unit(high)}.");
        }
        else if (low is not null)
            notes.Add($"{(lowerExclusive ? "Greater than" : "At least")} {low}{Unit(low)}.");
        else
            notes.Add($"{(upperExclusive ? "Less than" : "At most")} {high}{Unit(high!)}.");
    }

    private static bool AtTypeLimit(JsonElement bound) =>
        bound.TryGetDouble(out var value)
        && (value is int.MaxValue or int.MinValue or long.MaxValue or long.MinValue
            || double.IsInfinity(value) || Math.Abs(value) == double.MaxValue);

    /// <summary>A default as the model reads it: a string as its text, anything else as its JSON.</summary>
    private static string Written(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when value.GetString() is { Length: > 0 } text => text,
        _ => value.GetRawText(),
    };

    /// <summary>The description with the notes after it, the description ended as a sentence first.</summary>
    private static string Sentences(string description, List<string> notes)
    {
        if (notes.Count == 0)
            return description;

        var text = new StringBuilder(description.TrimEnd());
        if (text.Length > 0)
        {
            if (text[^1] is not ('.' or '!' or '?'))
                text.Append('.');
            text.Append(' ');
        }

        return text.Append(string.Join(' ', notes)).ToString();
    }

    private static string? SingleType(JsonElement types)
    {
        var names = types.EnumerateArray().ToList();
        if (names.Any(n => n.ValueKind != JsonValueKind.String))
            return null;

        var others = names.Where(n => !IsNullName(n)).ToList();
        return others.Count == 1 ? others[0].GetString() : null;
    }

    private static bool IsNullName(JsonElement name) => name.ValueKind == JsonValueKind.String && name.GetString() == "null";

    private static bool IsNullSchema(JsonElement branch) =>
        branch.ValueKind == JsonValueKind.Object && branch.TryGetProperty("type", out var type) && IsNullName(type);

    private static JsonElement? Find(List<(string Name, JsonElement Value)> members, string name)
    {
        foreach (var member in members)
            if (member.Name == name)
                return member.Value;
        return null;
    }
}
