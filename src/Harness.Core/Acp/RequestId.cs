using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Harness.Acp;

/// <summary>What a JSON-RPC message says of its id.</summary>
internal enum RequestIdKind
{
    /// <summary>The message has no id: it is a notification.</summary>
    Absent,
    Null,
    Number,
    Text,
}

/// <summary>A JSON-RPC request id, answered exactly as it came: a number stays a number, a text a text.</summary>
[JsonConverter(typeof(RequestIdConverter))]
internal readonly record struct RequestId(RequestIdKind Kind, long Number = 0, string? Text = null)
{
    public static RequestId Null { get; } = new(RequestIdKind.Null);

    public static RequestId Of(long number) => new(RequestIdKind.Number, number);
}

internal sealed class RequestIdConverter : JsonConverter<RequestId>
{
    public override bool HandleNull => true;

    public override RequestId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Null => RequestId.Null,
        JsonTokenType.String => new RequestId(RequestIdKind.Text, Text: reader.GetString()),
        JsonTokenType.Number when reader.TryGetInt64(out var number) => RequestId.Of(number),
        _ => throw new JsonException("A request id is a string or an integer."),
    };

    public override void Write(Utf8JsonWriter writer, RequestId value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case RequestIdKind.Number: writer.WriteNumberValue(value.Number); break;
            case RequestIdKind.Text: writer.WriteStringValue(value.Text); break;
            default: writer.WriteNullValue(); break;
        }
    }
}
