using System.Buffers.Binary;
using System.Globalization;
using System.Text;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Attachments;

/// <summary>
/// What an upload is taken as: the kind and type its bytes are, never what its name or the request
/// says, and the bytes kept.
/// </summary>
/// <remarks>
/// <para>
/// <b>An image is a PNG or a JPEG</b>, the two the model server decodes; a surface converts anything else
/// before it uploads. Its size is read from its header and checked before anything else is done with it.
/// What a camera or an editor writes beside the picture is taken out: where it was taken, the device,
/// the software, comments, text. That is EXIF and XMP and the other application segments of a JPEG
/// (its colour profile and Adobe marker stay, which decide how it is drawn) and the text, time and EXIF
/// chunks of a PNG. The picture itself is kept byte for byte, so nothing is decoded or re-encoded here.
/// </para>
/// <para>
/// <b>A text file is UTF-8 with no NUL</b>, and is measured in tokens as the context fitter would count
/// it. A file too long for a message is refused with how to make it fit.
/// </para>
/// <para>
/// <b>A document is a PDF</b> that PdfPig opens, of up to <see cref="AttachmentOptions.MaxImageBytes"/>: the bytes are
/// kept as they came, and its text is read where it is used (<see cref="DocumentText"/>). One with no text layer, a
/// scan, is taken too.
/// </para>
/// </remarks>
internal static class AttachmentIntake
{
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string PlainText = "text/plain";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly HashSet<string> PngMetadata = new(StringComparer.Ordinal) { "tEXt", "zTXt", "iTXt", "eXIf", "tIME" };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>An upload as it is kept.</summary>
    /// <param name="Kind"><see cref="TurnAttachment.Image"/>, <see cref="TurnAttachment.Text"/> or <see cref="TurnAttachment.Document"/>.</param>
    /// <param name="Name">The file's name, its last path segment only.</param>
    /// <param name="TextTokens">What a text file comes to; 0 for an image or a document.</param>
    public sealed record Taken(string Kind, string MimeType, string Name, byte[] Bytes, int TextTokens);

    /// <summary>
    /// <paramref name="bytes"/> as an attachment named <paramref name="name"/>, or why it is refused.
    /// <paramref name="tokens"/> measures characters as the fitter counts them.
    /// </summary>
    public static (Taken? Value, string? Refusal) Take(
        byte[] bytes, string? name, AttachmentOptions limits, Func<int, int> tokens)
    {
        var display = NameOf(name);
        if (bytes.Length == 0)
            return (null, $"`{display}` is empty.");

        if (bytes.AsSpan().StartsWith(PngSignature))
            return Image(bytes, display, Png, limits);
        if (bytes is [0xFF, 0xD8, 0xFF, ..])
            return Image(bytes, display, Jpeg, limits);
        if (DocumentText.IsPdf(bytes))
            return Document(bytes, display, limits);
        return Text(bytes, display, limits, tokens);
    }

    /// <summary><paramref name="bytes"/> as a picture named <paramref name="name"/>: a PNG or a JPEG within the limits, or why it is refused.</summary>
    public static (Taken? Value, string? Refusal) Picture(byte[] bytes, string name, AttachmentOptions limits)
    {
        if (bytes.AsSpan().StartsWith(PngSignature))
            return Image(bytes, name, Png, limits);
        if (bytes is [0xFF, 0xD8, 0xFF, ..])
            return Image(bytes, name, Jpeg, limits);
        return (null, $"`{name}` is not a PNG or a JPEG.");
    }

    /// <summary>The refusal of a text file, or of the files of a message, that come to more than a message takes.</summary>
    public static string TooLong(string what, int tokens, int max) =>
        $"{what} {(what.StartsWith('`') ? "comes" : "come")} to about {tokens.ToString("N0", CultureInfo.InvariantCulture)} tokens, and the files of a message may come to "
        + $"{max.ToString("N0", CultureInfo.InvariantCulture)} together. Attach the part that matters instead: the last lines of a log, "
        + "the lines around an error, one stretch of time, or one section of a config.";

    private static string NameOf(string? name)
    {
        var last = Path.GetFileName((name ?? "").Replace('\\', '/')).Trim();
        if (last.Length == 0)
            return "attachment";
        return last.Length <= 200 ? last : last[..200];
    }

    private static (Taken?, string?) Image(byte[] bytes, string name, string mime, AttachmentOptions limits)
    {
        if (bytes.Length > limits.MaxImageBytes)
            return (null, $"`{name}` is {Megabytes(bytes.Length)} MB, and an image may be up to {Megabytes(limits.MaxImageBytes)} MB.");

        var size = mime == Png ? PngSize(bytes) : JpegSize(bytes);
        if (size is not { } dimensions)
            return (null, $"`{name}` is not a picture that can be read.");

        var pixels = (long)dimensions.Width * dimensions.Height;
        if (pixels > limits.MaxImagePixels)
            return (null, $"`{name}` is {dimensions.Width}x{dimensions.Height} pixels, and an image may have up to "
                          + $"{limits.MaxImagePixels / 1_000_000} million.");

        var kept = mime == Png ? StripPng(bytes) : StripJpeg(bytes);
        return kept is null
            ? (null, $"`{name}` is not a picture that can be read.")
            : (new Taken(TurnAttachment.Image, mime, name, kept, 0), null);
    }

    private static (Taken?, string?) Document(byte[] bytes, string name, AttachmentOptions limits)
    {
        if (bytes.Length > limits.MaxImageBytes)
            return (null, $"`{name}` is {Megabytes(bytes.Length)} MB, and a PDF may be up to {Megabytes(limits.MaxImageBytes)} MB.");
        return DocumentText.Pages(bytes) is null
            ? (null, $"`{name}` is not a PDF that can be read: it is damaged or locked with a password.")
            : (new Taken(TurnAttachment.Document, DocumentText.Pdf, name, bytes, 0), null);
    }

    private static (Taken?, string?) Text(byte[] bytes, string name, AttachmentOptions limits, Func<int, int> tokens)
    {
        const string NotReadable = "is not a PNG or JPEG picture, a PDF or a text file. Convert a picture to PNG or JPEG, or attach the file as text.";
        if (Array.IndexOf(bytes, (byte)0) >= 0)
            return (null, $"`{name}` {NotReadable}");

        string text;
        try
        {
            text = StrictUtf8.GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return (null, $"`{name}` {NotReadable}");
        }

        var count = tokens(text.Length);
        if (bytes.Length > limits.MaxTextBytes || count > limits.MaxTextTokens)
            return (null, TooLong($"`{name}`", count, limits.MaxTextTokens));

        return (new Taken(TurnAttachment.Text, PlainText, name, StrictUtf8.GetBytes(text), count), null);
    }

    private static string Megabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture);

    // ---- PNG ------------------------------------------------------------------------------------

    private static (int Width, int Height)? PngSize(byte[] bytes)
    {
        // The signature, then IHDR: length (4), type (4), width (4), height (4).
        if (bytes.Length < 24 || Encoding.ASCII.GetString(bytes, 12, 4) != "IHDR")
            return null;
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20));
        return width > 0 && height > 0 ? (width, height) : null;
    }

    private static byte[]? StripPng(byte[] bytes)
    {
        using var kept = new MemoryStream(bytes.Length);
        kept.Write(PngSignature);
        var at = PngSignature.Length;
        while (at + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            if (length < 0 || at + 12L + length > bytes.Length)
                return null;

            var type = Encoding.ASCII.GetString(bytes, at + 4, 4);
            var whole = 12 + length;
            if (!PngMetadata.Contains(type))
                kept.Write(bytes, at, whole);
            at += whole;
            if (type == "IEND")
                return kept.ToArray();
        }

        return null;
    }

    // ---- JPEG -----------------------------------------------------------------------------------

    private static (int Width, int Height)? JpegSize(byte[] bytes)
    {
        foreach (var (marker, at, length) in JpegSegments(bytes))
        {
            if (IsStartOfFrame(marker) && length >= 7)
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 5));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 7));
                return width > 0 && height > 0 ? (width, height) : null;
            }
        }

        return null;
    }

    private static byte[]? StripJpeg(byte[] bytes)
    {
        using var kept = new MemoryStream(bytes.Length);
        kept.Write(bytes, 0, 2);
        foreach (var (marker, at, length) in JpegSegments(bytes))
        {
            if (marker == 0xDA)
            {
                // The scan and everything after it is the picture: kept as it is.
                kept.Write(bytes, at, bytes.Length - at);
                return kept.ToArray();
            }

            if (!IsMetadata(bytes, marker, at, length))
                kept.Write(bytes, at, 2 + length);
        }

        return null;
    }

    // The segments before the scan, each as its marker, where it starts (its 0xFF) and its length field.
    private static IEnumerable<(byte Marker, int At, int Length)> JpegSegments(byte[] bytes)
    {
        var at = 2;
        while (at + 4 <= bytes.Length)
        {
            if (bytes[at] != 0xFF)
                yield break;

            var marker = bytes[at + 1];
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2));
            if (length < 2 || at + 2 + length > bytes.Length)
                yield break;

            yield return (marker, at, length);
            if (marker == 0xDA)
                yield break;
            at += 2 + length;
        }
    }

    private static bool IsStartOfFrame(byte marker) =>
        marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;

    // APP1 to APP15 and comments, except the colour profile (APP2 ICC_PROFILE) and Adobe's marker (APP14).
    private static bool IsMetadata(byte[] bytes, byte marker, int at, int length)
    {
        if (marker == 0xFE)
            return true;
        if (marker is < 0xE1 or > 0xEF)
            return false;
        var payload = Encoding.ASCII.GetString(bytes, at + 4, Math.Min(12, length - 2));
        if (marker == 0xE2 && payload.StartsWith("ICC_PROFILE", StringComparison.Ordinal))
            return false;
        return !(marker == 0xEE && payload.StartsWith("Adobe", StringComparison.Ordinal));
    }
}
