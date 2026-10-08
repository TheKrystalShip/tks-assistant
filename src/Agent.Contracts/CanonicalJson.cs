using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// A JSON value written in one fixed form: compact, with every object's properties in ordinal order
/// at every depth. Two values that mean the same thing write the same text, whatever order the
/// properties arrived in and however the original was spaced.
/// </summary>
public static class CanonicalJson
{
    /// <summary>
    /// The canonical text of <paramref name="value"/>. <paramref name="mapString"/>, when given, is
    /// applied to every string value (not to property names), for a caller that compares values loosely.
    /// </summary>
    public static string Write(JsonElement value, Func<string, string>? mapString = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteValue(writer, value, mapString);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, Func<string, string>? mapString)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteValue(writer, property.Value, mapString);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray())
                    WriteValue(writer, element, mapString);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when mapString is not null:
                writer.WriteStringValue(mapString(value.GetString()!));
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
