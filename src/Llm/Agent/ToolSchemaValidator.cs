using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Checks a tool call's arguments against the tool's JSON Schema and, before that, coerces the
/// arguments a small model gets slightly wrong. It reads the subset of JSON Schema tool definitions
/// use: <c>type</c> (one name or several), <c>properties</c>, <c>required</c>, <c>enum</c>,
/// <c>items</c> and <c>additionalProperties</c>. A keyword outside that subset is not checked.
/// </summary>
internal static class ToolSchemaValidator
{
    /// <summary>
    /// The ways <paramref name="value"/> fails <paramref name="schema"/>, each one a sentence a model
    /// can act on; empty when it satisfies it.
    /// </summary>
    public static IReadOnlyList<string> Validate(JsonElement schema, JsonElement value)
    {
        var problems = new List<string>();
        Check(schema, value, string.Empty, problems);
        return problems;
    }

    /// <summary>
    /// <paramref name="arguments"/> with each value brought to the type its schema asks for, where that
    /// can be done without guessing: a string holding a number becomes the number for an
    /// <c>integer</c> or <c>number</c> property, <c>"true"</c> and <c>"false"</c> become booleans, a
    /// string holding a JSON array or object becomes it, and a scalar given for an <c>array</c>
    /// property becomes a one-element array, a number or boolean given for a <c>string</c> property
    /// becomes its JSON spelling as text, and text given as an item of a list of objects whose one required property is
    /// text becomes that object. A null for an optional property that does not allow null
    /// is dropped. Anything else is kept exactly as sent.
    /// </summary>
    public static JsonElement Coerce(JsonElement schema, JsonElement arguments)
    {
        if (schema.ValueKind != JsonValueKind.Object || arguments.ValueKind != JsonValueKind.Object)
            return arguments;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCoerced(writer, schema, arguments);

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    // ── Validation ──────────────────────────────────────────────────────────────────────────────

    private static void Check(JsonElement schema, JsonElement value, string path, List<string> problems)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return;

        var types = TypeNames(schema);
        if (types.Count > 0 && !types.Any(type => IsType(value, type)))
        {
            problems.Add($"{Label(path)} must be {string.Join(" or ", types.Select(Article))} but is {KindName(value)}");
            return;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && !allowed.EnumerateArray().Any(candidate => Same(candidate, value)))
        {
            problems.Add(
                $"{Label(path)} must be one of {string.Join(", ", allowed.EnumerateArray().Select(a => a.GetRawText()))}"
                + $" but is {value.GetRawText()}");
            return;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject(schema, value, path, problems);
                break;
            case JsonValueKind.Array when schema.TryGetProperty("items", out var items):
                var index = 0;
                foreach (var element in value.EnumerateArray())
                    Check(items, element, $"{path}[{index++}]", problems);
                break;
        }
    }

    private static void CheckObject(JsonElement schema, JsonElement value, string path, List<string> problems)
    {
        var properties = Properties(schema);

        // A required property sent as null counts as missing, and is reported once.
        var missing = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String)
                    continue;
                // One that declares a default is asked for so the model decides it; left out, it is that default.
                if ((!value.TryGetProperty(name.GetString()!, out var present) || present.ValueKind == JsonValueKind.Null)
                    && !(properties is { } declared && declared.TryGetProperty(name.GetString()!, out var said)
                        && said.ValueKind == JsonValueKind.Object && said.TryGetProperty("default", out _)))
                {
                    missing.Add(name.GetString()!);
                    problems.Add($"missing required property '{Join(path, name.GetString()!)}'");
                }
            }
        }

        // A property the schema does not declare, sent beside a missing required one, is usually that
        // property misspelt: it is named back with the ones the tool takes, so the next call can fix it.
        var undeclared = new List<string>();
        foreach (var property in value.EnumerateObject())
        {
            if (missing.Contains(property.Name))
                continue;

            if (properties is not null && properties.Value.TryGetProperty(property.Name, out var propertySchema))
            {
                Check(propertySchema, property.Value, Join(path, property.Name), problems);
                continue;
            }

            if (!schema.TryGetProperty("additionalProperties", out var additional))
            {
                undeclared.Add(property.Name);
                continue;
            }

            if (additional.ValueKind == JsonValueKind.False)
            {
                var known = properties is null
                    ? string.Empty
                    : $" (known properties: {string.Join(", ", properties.Value.EnumerateObject().Select(p => p.Name))})";
                problems.Add($"unknown property '{Join(path, property.Name)}'{known}");
            }
            else if (additional.ValueKind == JsonValueKind.Object)
            {
                Check(additional, property.Value, Join(path, property.Name), problems);
            }
        }

        if (missing.Count > 0 && undeclared.Count > 0 && properties is not null)
        {
            var sent = string.Join(", ", undeclared.Select(n => $"'{Join(path, n)}'"));
            var known = string.Join(", ", properties.Value.EnumerateObject().Select(p => p.Name));
            var of = path.Length == 0 ? "" : $" of {Label(path)}";
            problems.Add($"{sent} {(undeclared.Count == 1 ? "is not a property" : "are not properties")}{of}; "
                         + $"the properties are: {known}");
        }
    }

    private static List<string> TypeNames(JsonElement schema)
    {
        var names = new List<string>();
        if (!schema.TryGetProperty("type", out var type))
            return names;

        if (type.ValueKind == JsonValueKind.String)
            names.Add(type.GetString()!);
        else if (type.ValueKind == JsonValueKind.Array)
            names.AddRange(type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!));

        return names;
    }

    private static JsonElement? Properties(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties
            : null;

    private static bool IsType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && IsWhole(value),
        _ => true,
    };

    private static bool IsWhole(JsonElement number) =>
        number.TryGetInt64(out _)
        || (number.TryGetDouble(out var d) && double.IsFinite(d) && d == Math.Floor(d));

    private static bool Same(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
            return a.TryGetDouble(out var x) && b.TryGetDouble(out var y) && x == y;
        if (a.ValueKind != b.ValueKind)
            return false;
        return a.ValueKind switch
        {
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            JsonValueKind.Object or JsonValueKind.Array => a.GetRawText() == b.GetRawText(),
            _ => true,
        };
    }

    private static string Label(string path) => path.Length == 0 ? "the arguments" : $"'{path}'";

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private static string Article(string type) => type switch
    {
        "object" => "an object",
        "array" => "an array",
        "string" => "a string",
        "boolean" => "a boolean",
        "integer" => "an integer",
        "number" => "a number",
        "null" => "null",
        _ => type,
    };

    private static string KindName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        _ => "null",
    };

    // ── Coercion ────────────────────────────────────────────────────────────────────────────────

    private static void WriteCoerced(Utf8JsonWriter writer, JsonElement schema, JsonElement value, bool item = false)
    {
        // A choice written with another case, or with "_" or " " where the choice has "-", is that choice: new_server is new-server.
        if (value.ValueKind == JsonValueKind.String && NearChoice(schema, value.GetString()!) is { } choice)
        {
            writer.WriteStringValue(choice);
            return;
        }

        var types = schema.ValueKind == JsonValueKind.Object ? TypeNames(schema) : [];
        if (types.Count == 0 || types.Any(type => IsType(value, type)))
        {
            WriteStructure(writer, schema, value);
            return;
        }

        foreach (var type in types)
        {
            if (value.ValueKind == JsonValueKind.String && TryWriteFromString(writer, schema, type, value.GetString()!))
                return;
        }

        // Text in a list of objects of one required text field is that field: a choice written as its label.
        if (item && types.Contains("object") && value.ValueKind == JsonValueKind.String && SoleRequiredText(schema) is { } field)
        {
            writer.WriteStartObject();
            writer.WriteString(field, value.GetString());
            writer.WriteEndObject();
            return;
        }

        // A number or flag where text is wanted reads as its JSON spelling, as ToolArguments reads it.
        if (types.Contains("string") && value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            writer.WriteStringValue(value.GetRawText());
            return;
        }

        if (types.Contains("array") && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                or JsonValueKind.True or JsonValueKind.False)
        {
            writer.WriteStartArray();
            WriteCoerced(writer, schema.TryGetProperty("items", out var items) ? items : default, value, item: true);
            writer.WriteEndArray();
            return;
        }

        value.WriteTo(writer);
    }

    // The one property an object schema requires, when it is text; null otherwise.
    private static string? SoleRequiredText(JsonElement schema)
    {
        if (!schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array
            || required.GetArrayLength() != 1 || required[0].ValueKind != JsonValueKind.String)
            return null;
        var name = required[0].GetString()!;
        return Properties(schema) is { } properties && properties.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Object && TypeNames(property).Contains("string")
            ? name
            : null;
    }

    // The one choice of a text enum that the value names but for case and separators; null when the value is a choice
    // as written, names none, or names several.
    private static string? NearChoice(JsonElement schema, string value)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("enum", out var allowed) || allowed.ValueKind != JsonValueKind.Array)
            return null;
        var choices = allowed.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToList();
        if (choices.Contains(value, StringComparer.Ordinal))
            return null;
        var key = Folded(value);
        var near = choices.Where(c => Folded(c) == key).Distinct().ToList();
        return near.Count == 1 ? near[0] : null;
    }

    // The one declared property an undeclared name means but for case, "_" or "-", or a plural "s": time is times. Null
    // when the name is declared, names none or several, or the property it means was sent as well.
    private static string? NearProperty(JsonElement properties, JsonElement value, string sent)
    {
        if (properties.TryGetProperty(sent, out _))
            return null;
        var key = Bare(sent);
        var near = properties.EnumerateObject().Select(p => p.Name)
            .Where(n => Bare(n) == key || Bare(n) == key + "s" || Bare(n) + "s" == key)
            .ToList();
        return near.Count == 1 && !value.TryGetProperty(near[0], out _) ? near[0] : null;
    }

    private static string Bare(string name) => name.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");

    private static string Folded(string text) =>
        text.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');

    // A value already of an accepted kind: only its children may need coercing.
    private static void WriteStructure(Utf8JsonWriter writer, JsonElement schema, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(writer, schema, value);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                var items = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("items", out var itemSchema)
                    ? itemSchema
                    : default;
                foreach (var element in value.EnumerateArray())
                    WriteCoerced(writer, items, element, item: true);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement schema, JsonElement value)
    {
        var properties = schema.ValueKind == JsonValueKind.Object ? Properties(schema) : null;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String))
                required.Add(name.GetString()!);
        }

        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject())
        {
            JsonElement propertySchema = default;
            var name = properties is null ? property.Name : NearProperty(properties.Value, value, property.Name) ?? property.Name;
            var known = properties is not null && properties.Value.TryGetProperty(name, out propertySchema);
            if (!known && schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("additionalProperties", out var additional)
                && additional.ValueKind == JsonValueKind.Object)
                propertySchema = additional;

            if (property.Value.ValueKind == JsonValueKind.Null && known && !required.Contains(property.Name)
                && propertySchema.ValueKind == JsonValueKind.Object && !TypeNames(propertySchema).Contains("null"))
                continue;

            writer.WritePropertyName(name);
            WriteCoerced(writer, propertySchema, property.Value);
        }
        writer.WriteEndObject();
    }

    private static bool TryWriteFromString(Utf8JsonWriter writer, JsonElement schema, string type, string text)
    {
        var trimmed = text.Trim();
        switch (type)
        {
            case "integer":
                if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                {
                    writer.WriteNumberValue(whole);
                    return true;
                }
                return false;

            case "number":
                if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exact))
                {
                    writer.WriteNumberValue(exact);
                    return true;
                }
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
                {
                    writer.WriteNumberValue(real);
                    return true;
                }
                return false;

            case "boolean":
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteBooleanValue(true);
                    return true;
                }
                if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    writer.WriteBooleanValue(false);
                    return true;
                }
                return false;

            case "array":
            case "object":
                var wanted = type == "array" ? JsonValueKind.Array : JsonValueKind.Object;
                if (trimmed.Length == 0 || trimmed[0] != (type == "array" ? '[' : '{'))
                    return false;
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    if (document.RootElement.ValueKind != wanted)
                        return false;
                    WriteStructure(writer, schema, document.RootElement);
                    return true;
                }
                catch (JsonException)
                {
                    return false;
                }

            default:
                return false;
        }
    }
}
