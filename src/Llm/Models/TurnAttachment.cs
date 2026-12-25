namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A file a person attached to a message, as the turn's record keeps it: what it is, never its bytes.
/// The bytes are the attachment store's (<see cref="Interfaces.IAttachmentStore"/>), read again when
/// the turn is replayed or a surface shows it.
/// </summary>
public sealed record TurnAttachment
{
    /// <summary>A picture, shown to the model as an image.</summary>
    public const string Image = "image";

    /// <summary>A text file, put in the message as a fenced block under its name.</summary>
    public const string Text = "text";

    /// <summary>A PDF, put in the message as its text (<see cref="DocumentText"/>) is, a fenced block under its name.</summary>
    public const string Document = "document";

    /// <summary>The store's id for the attachment.</summary>
    public required string Id { get; init; }

    /// <summary><see cref="Image"/>, <see cref="Text"/> or <see cref="Document"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The file's name, as the person's device gave it.</summary>
    public required string Name { get; init; }

    /// <summary>The bytes' media type: <c>image/png</c>, <c>image/jpeg</c>, <c>text/plain</c> or <c>application/pdf</c>.</summary>
    public required string MimeType { get; init; }

    /// <summary>The size of the bytes.</summary>
    public required long Size { get; init; }

    /// <summary>
    /// For a document in a message: how many of its pages, from the first, the message carries, decided when the message
    /// claimed it by what fits beside its other files; null for every other attachment. The turn's record keeps it, so a
    /// replayed turn shows the pages it showed. For a scan it is how many of its pages the message shows as pictures.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Pages { get; init; }
}

/// <summary>An attachment, whose it is, and how to read its bytes.</summary>
/// <param name="Attachment">What it is.</param>
/// <param name="Owner">The person's scope it was uploaded under.</param>
/// <param name="ConversationId">The conversation a turn used it in; null while no turn has.</param>
/// <param name="Read">Reads the file itself. A picture can be tens of megabytes, so it is read when it is
/// used and not held.</param>
public sealed record StoredAttachment(TurnAttachment Attachment, string Owner, string? ConversationId, Func<byte[]> Read)
{
    /// <summary>An attachment whose bytes are already in hand.</summary>
    public StoredAttachment(TurnAttachment attachment, string owner, string? conversationId, byte[] bytes)
        : this(attachment, owner, conversationId, () => bytes)
    {
    }

    /// <summary>The file itself, read now.</summary>
    public byte[] Bytes => Read();

    /// <summary>The attachment as the turn <paramref name="recorded"/> it: with the pages that turn's message carried.</summary>
    public StoredAttachment AsRecorded(TurnAttachment recorded) =>
        recorded.Pages == Attachment.Pages ? this : this with { Attachment = Attachment with { Pages = recorded.Pages } };
}
