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

    /// <summary>The store's id for the attachment.</summary>
    public required string Id { get; init; }

    /// <summary><see cref="Image"/> or <see cref="Text"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The file's name, as the person's device gave it.</summary>
    public required string Name { get; init; }

    /// <summary>The bytes' media type: <c>image/png</c>, <c>image/jpeg</c> or <c>text/plain</c>.</summary>
    public required string MimeType { get; init; }

    /// <summary>The size of the bytes.</summary>
    public required long Size { get; init; }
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
}
