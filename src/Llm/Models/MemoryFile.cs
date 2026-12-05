namespace TheKrystalShip.Llm.Models;

/// <summary>A file kept with a memory entry: a picture, a text file or a document a person shared, kept whole.</summary>
/// <param name="Id">The file's id within its entry.</param>
/// <param name="Kind"><see cref="TurnAttachment.Image"/>, <see cref="TurnAttachment.Text"/> or <see cref="TurnAttachment.Document"/>, as an attachment's kind.</param>
/// <param name="Name">The file's name, as the person's device gave it.</param>
/// <param name="MimeType">The bytes' media type.</param>
/// <param name="Size">The size of the bytes.</param>
public sealed record MemoryFile(string Id, string Kind, string Name, string MimeType, long Size);
