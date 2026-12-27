using System.Text;

namespace TheKrystalShip.Acp;

/// <summary>A file the client sent with a message.</summary>
/// <param name="Name">What it is called.</param>
/// <param name="Bytes">What it holds.</param>
/// <param name="Shown">How the message shows it: a picture as it is, any other file by its name.</param>
internal sealed record PromptFile(string Name, byte[] Bytes, ContentBlock Shown)
{
    private const string Kept = "tks-file:";

    /// <summary>What the harness calls the file, when it already holds it.</summary>
    public string? Id { get; init; }

    /// <summary>The address of a file by what the harness calls it, for a client that gives and takes files beside the connection.</summary>
    public static string UriOfKept(string id) => Kept + Uri.EscapeDataString(id);

    /// <summary>The file a link names, when it names one that the harness holds.</summary>
    public static PromptFile? Of(LinkBlock link) => link.Uri.StartsWith(Kept, StringComparison.Ordinal)
        ? new PromptFile(link.Name, [], link) { Id = Uri.UnescapeDataString(link.Uri[Kept.Length..]) }
        : null;

    /// <summary>The address of a file that has only a name.</summary>
    public static string UriOf(string name) => $"attachment:{Uri.EscapeDataString(name)}";

    public static PromptFile Of(ImageBlock image)
    {
        var bytes = Bytes64(image.Data);
        return new PromptFile(NameOf(image.Uri) ?? $"picture.{image.MimeType.Split('/')[^1]}", bytes, image);
    }

    public static PromptFile Of(EmbeddedFile file)
    {
        var name = NameOf(file.Uri) ?? "file.txt";
        var bytes = file.Text is { } text ? Encoding.UTF8.GetBytes(text) : Bytes64(file.Blob);
        return new PromptFile(name, bytes, new LinkBlock(name, file.Uri ?? UriOf(name), file.MimeType));
    }

    // The last part of an address, whatever its kind.
    private static string? NameOf(string? uri) =>
        Uri.UnescapeDataString((uri ?? "").Split('?', '#')[0].TrimEnd('/')).Split('/', ':')[^1] is { Length: > 0 } name ? name : null;

    private static byte[] Bytes64(string? data)
    {
        try
        {
            return Convert.FromBase64String(data ?? throw RpcException.InvalidParams("A file of the prompt holds nothing."));
        }
        catch (FormatException)
        {
            throw RpcException.InvalidParams("A file of the prompt is not base64.");
        }
    }
}
