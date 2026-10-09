using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>The plugin's tool catalog as a surface lists it: names, descriptions and a flat list of parameters.</summary>
internal static class ToolCatalogView
{
    public static ToolList Of(PluginProfile profile) => new()
    {
        Tools =
        [
            .. profile.Tools.Select(tool => new ToolView
            {
                Name = tool.Name,
                Description = tool.Description,
                Class = tool.Class,
                Deferred = tool.Deferred ? true : null,
                Parameters = Parameters(tool.Parameters),
            }),
        ],
    };

    private static List<ToolParameterView> Parameters(JsonElement schema)
    {
        var parameters = new List<ToolParameterView>();
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return parameters;

        var required = schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

        foreach (var property in properties.EnumerateObject())
        {
            var allowed = property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()).ToList()
                    : null;

            parameters.Add(new ToolParameterView
            {
                Name = property.Name,
                Description = StringOf(property.Value, "description"),
                Required = required.Contains(property.Name),
                Type = TypeOf(property.Value),
                AllowedValues = allowed,
            });
        }

        return parameters;
    }

    private static string? StringOf(JsonElement schema, string name) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The type of a property; a union such as <c>["string","null"]</c> is its first type that is not <c>null</c>.</summary>
    private static string TypeOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type))
            return "string";

        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString()!,
            JsonValueKind.Array => type.EnumerateArray()
                .Where(t => t.ValueKind == JsonValueKind.String && t.GetString() != "null")
                .Select(t => t.GetString()!)
                .FirstOrDefault() ?? "string",
            _ => "string",
        };
    }
}
