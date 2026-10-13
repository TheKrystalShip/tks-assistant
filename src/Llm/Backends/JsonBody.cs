using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Llm.Backends;

/// <summary>A request body serialized straight into the connection as it is sent.</summary>
/// <remarks>
/// A turn that carries pictures is mostly their base64, and a conversation's window holds a score of
/// them. Written as it goes, chunked, the request is never held whole: a picture is read and encoded as
/// its message is written and is garbage once that message is sent. Sending it again, as a client does
/// for a connection that closed before answering, writes it again from the same value.
/// </remarks>
internal sealed class JsonBody<T> : HttpContent
{
    private readonly T _value;
    private readonly JsonTypeInfo<T> _type;

    public JsonBody(T value, JsonTypeInfo<T> type)
    {
        _value = value;
        _type = type;
        Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        JsonSerializer.SerializeAsync(stream, _value, _type, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

internal static class JsonBody
{
    public static JsonBody<T> Of<T>(T value, JsonTypeInfo<T> type) => new(value, type);
}
