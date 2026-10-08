using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// A tool as both backends are told about it: <c>{"type":"function","function":{…}}</c>.
/// </summary>
/// <remarks>
/// The shape is declared rather than assembled from anonymous objects because the request bodies it
/// sits inside are serialized through a source-generated context. A type the generator cannot see is
/// a type that cannot be sent from a trimmed or ahead-of-time-compiled host.
/// </remarks>
public sealed record ToolFunctionPayload
{
    [JsonPropertyName("type")] public string Type { get; init; } = "function";
    [JsonPropertyName("function")] public ToolFunctionBody Function { get; init; } = new();
}

public sealed record ToolFunctionBody
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("description")] public string Description { get; init; } = "";

    /// <summary>The tool's argument schema, written exactly as the definition holds it.</summary>
    [JsonPropertyName("parameters")] public JsonElement Parameters { get; init; } = ToolSchema.NoParameters;
}

/// <summary>
/// Builds and reads tool parameter schemas, and renders a tool definition as the JSON-schema function
/// object every backend expects. Ollama and llama-server take the same shape here, so both build it
/// from this one place — a tool that is described differently to two backends is a tool whose routing
/// cannot be compared between them.
/// </summary>
public static class ToolSchema
{
    /// <summary>The schema of a tool that takes no arguments.</summary>
    public static JsonElement NoParameters { get; } = BuildParameters([]);

    /// <summary>Wraps a tool as <c>{"type":"function","function":{…}}</c>.</summary>
    public static ToolFunctionPayload BuildFunction(LlmToolDefinition tool) => new()
    {
        Function = new ToolFunctionBody
        {
            Name = tool.Name,
            Description = tool.Description,
            Parameters = tool.ParametersSchema.ValueKind == JsonValueKind.Object
                ? tool.ParametersSchema
                : NoParameters,
        },
    };

    /// <summary>
    /// The object schema for a flat parameter list: one property per parameter, in order, with its
    /// type, description and — where it has a closed set — its <c>enum</c>. The <c>enum</c> key is
    /// left out entirely rather than sent empty.
    /// </summary>
    public static JsonElement BuildParameters(IReadOnlyList<LlmToolParameter> parameters)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");

            writer.WriteStartObject("properties");
            foreach (var parameter in parameters)
            {
                writer.WriteStartObject(parameter.Name);
                writer.WriteString("type", parameter.Type);
                writer.WriteString("description", parameter.Description);
                if (parameter.AllowedValues is { Count: > 0 } allowed)
                {
                    writer.WriteStartArray("enum");
                    foreach (var value in allowed)
                        writer.WriteStringValue(value);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            writer.WriteStartArray("required");
            foreach (var parameter in parameters.Where(p => p.Required))
                writer.WriteStringValue(parameter.Name);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return ParseSchema(buffer.ToArray());
    }

    /// <summary>
    /// A schema from JSON text. The text must be a JSON object; anything else is not a schema a model
    /// can be told about, and is refused here rather than at the first request that carries it.
    /// </summary>
    /// <exception cref="ArgumentException">The text is not a JSON object.</exception>
    public static JsonElement ParseSchema(string json)
    {
        try
        {
            return ParseSchema(System.Text.Encoding.UTF8.GetBytes(json));
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"The tool schema is not valid JSON: {ex.Message}", nameof(json), ex);
        }
    }

    private static JsonElement ParseSchema(byte[] utf8)
    {
        using var document = JsonDocument.Parse(utf8);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A tool schema must be a JSON object.", nameof(utf8));

        return document.RootElement.Clone();
    }

    /// <summary>
    /// The top-level properties of an object schema as a flat list. A property that is not itself a
    /// schema object is skipped; a missing <c>type</c> reads as a string.
    /// </summary>
    public static IReadOnlyList<LlmToolParameter> ReadParameters(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return [];

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredNames) && requiredNames.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in requiredNames.EnumerateArray())
                if (name.ValueKind == JsonValueKind.String)
                    required.Add(name.GetString()!);
        }

        var parameters = new List<LlmToolParameter>();
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
                continue;

            var value = property.Value;
            var type = value.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()!
                : "string";
            var description = value.TryGetProperty("description", out var descriptionElement)
                              && descriptionElement.ValueKind == JsonValueKind.String
                ? descriptionElement.GetString()!
                : string.Empty;

            List<string>? allowed = null;
            if (value.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
            {
                allowed = [.. enumElement.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString()!)];
                if (allowed.Count == 0)
                    allowed = null;
            }

            parameters.Add(new LlmToolParameter(
                property.Name, description, required.Contains(property.Name), type, allowed));
        }

        return parameters;
    }
}
