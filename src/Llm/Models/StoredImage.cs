namespace TheKrystalShip.Llm.Models;

/// <summary>Whether the person has chosen what becomes of a picture the harness drew.</summary>
public static class ImageDecisions
{
    /// <summary>Not chosen: the picture is removed when its time runs out.</summary>
    public const string Undecided = "undecided";

    /// <summary>Kept: the picture lasts as long as the conversation does.</summary>
    public const string Kept = "kept";
}

/// <summary>
/// A picture the harness drew for a conversation, and what it needs to show it: whose it is, where it
/// belongs, the job that drew it as the caller wrote it down, and how to read its bytes.
/// </summary>
/// <param name="Id">The store's id for the picture.</param>
/// <param name="Owner">The person's scope it was drawn for.</param>
/// <param name="ConversationId">The conversation it belongs to, as the conversation store keys it.</param>
/// <param name="Job">The job that drew it, as JSON the caller serialized; the store never reads it.</param>
/// <param name="State">An <see cref="ImageDecisions"/> token.</param>
/// <param name="CreatedAt">When it was drawn.</param>
/// <param name="MimeType">The bytes' media type.</param>
/// <param name="Size">The size of the bytes.</param>
/// <param name="Read">Reads the bytes; a picture can be megabytes, so it is read when it is used and not held.</param>
public sealed record StoredImage(
    string Id,
    string Owner,
    string ConversationId,
    string Job,
    string State,
    DateTimeOffset CreatedAt,
    string MimeType,
    long Size,
    Func<byte[]> Read)
{
    /// <summary>The picture itself, read now.</summary>
    public byte[] Bytes => Read();
}

/// <summary>A picture the store removed for lack of a decision.</summary>
/// <param name="Plugin">The plugin it belonged to.</param>
/// <param name="Owner">The person's scope.</param>
/// <param name="ConversationId">The conversation's store key.</param>
/// <param name="Id">The picture's id.</param>
public sealed record RemovedImage(string Plugin, string Owner, string ConversationId, string Id);
