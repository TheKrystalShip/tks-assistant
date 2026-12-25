using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One image shown to the model alongside a message's text.
/// </summary>
/// <remarks>
/// <para>
/// The bytes are carried rather than a URL, because the two backends want the image inline and
/// neither of them fetches anything: llama.cpp takes a <c>data:</c> URL inside its OpenAI-shaped
/// content array, and Ollama takes bare base64 in its own <c>images</c> field. A caller that has a
/// link fetches it under its own rules — its own timeout, its own size cap, its own politeness to
/// whoever is serving the picture — and hands over what came back.
/// </para>
/// <para>
/// <see cref="MimeType"/> is the type the bytes actually are, as the server that served them said,
/// and it reaches the wire verbatim. A vision model told an image is a JPEG when it is a PNG decodes
/// nothing.
/// </para>
/// </remarks>
/// <para>
/// The bytes are read when the request is written and not held: a conversation's pictures are kept
/// by the attachment store, and a message that carries one holds only how to read it, so a turn holds
/// none of them in memory but the one being written.
/// </para>
/// <param name="MimeType">The image's media type, such as <c>image/jpeg</c>.</param>
/// <param name="Read">Reads the encoded image.</param>
/// <param name="Name">The file's name, where a person attached it: what stands for the image in a
/// replayed turn that no longer shows it (<see cref="AttachmentMessage.Hidden"/>).</param>
/// <param name="Size">The size of the encoded image in bytes, known without reading it.</param>
public sealed record LlmImage(string MimeType, Func<byte[]> Read, string? Name = null, long Size = 0)
{
    /// <summary>
    /// The line that stands for the image once it is no longer shown, when it is not the one for a picture
    /// the person attached (<see cref="AttachmentMessage.Hidden"/>): a picture a tool showed names how to see it again.
    /// </summary>
    public string? HiddenAs { get; init; }

    /// <summary>The id of the attachment the image shows, for a picture of the person's; null for one a tool showed.</summary>
    public string? Attachment { get; init; }

    /// <summary>An image whose bytes are already in hand.</summary>
    public LlmImage(string mimeType, byte[] bytes, string? name = null)
        : this(mimeType, () => bytes, name, bytes.Length)
    {
    }

    /// <summary>The encoded image, read now.</summary>
    public byte[] Bytes => Read();

    /// <summary>The image base64-encoded, which is Ollama's <c>images</c> element.</summary>
    public string Base64() => Convert.ToBase64String(Bytes);

    /// <summary>The image as a <c>data:</c> URL, which is the OpenAI content part's <c>url</c>.</summary>
    public string DataUrl() => $"data:{MimeType};base64,{Base64()}";

    /// <summary>
    /// <see cref="DataUrl"/> as a JSON string value in UTF-8, quotes included, for a writer to take raw:
    /// the base64 is encoded once into the bytes that are sent, with no string between.
    /// </summary>
    public byte[] DataUrlJson()
    {
        var bytes = Bytes;
        var prefix = Encoding.UTF8.GetBytes($"\"data:{JsonEncodedText.Encode(MimeType)};base64,");
        var json = new byte[prefix.Length + System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(bytes.Length) + 1];
        prefix.CopyTo(json, 0);
        System.Buffers.Text.Base64.EncodeToUtf8(bytes, json.AsSpan(prefix.Length), out _, out var written);
        json[prefix.Length + written] = (byte)'"';
        return json;
    }
}
