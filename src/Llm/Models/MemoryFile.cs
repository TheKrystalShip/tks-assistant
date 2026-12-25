namespace TheKrystalShip.Llm.Models;

/// <summary>A file kept with a memory entry: a picture, a text file or a document a person shared, kept whole.</summary>
/// <param name="Id">The file's id within its entry.</param>
/// <param name="Kind"><see cref="TurnAttachment.Image"/>, <see cref="TurnAttachment.Text"/> or <see cref="TurnAttachment.Document"/>, as an attachment's kind.</param>
/// <param name="Name">The file's name, as the person's device gave it.</param>
/// <param name="MimeType">The bytes' media type.</param>
/// <param name="Size">The size of the bytes.</param>
/// <param name="Scan">Whether it is a document whose pages are pictures (<see cref="DocumentText.ScanPictures"/>).</param>
/// <param name="ReadAt">When the model read the file into its page (<see cref="MemoryRecord.Page"/>); null while it has not, and on an entry that is no page.</param>
public sealed record MemoryFile(string Id, string Kind, string Name, string MimeType, long Size, DateTimeOffset? ReadAt = null, bool Scan = false)
{
    /// <summary>Whether what it says is in pictures, so that only a reading turns it into text.</summary>
    public bool IsPicture => Kind == TurnAttachment.Image || Scan;
}
