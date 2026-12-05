namespace TheKrystalShip.Llm.Models;

/// <summary>A file kept with a memory entry: a picture or a text file a person shared, kept whole.</summary>
/// <param name="Id">The file's id within its entry.</param>
/// <param name="Kind"><see cref="TurnAttachment.Image"/> or <see cref="TurnAttachment.Text"/>, as an attachment's kind.</param>
/// <param name="Name">The file's name, as the person's device gave it.</param>
/// <param name="MimeType">The bytes' media type.</param>
/// <param name="Size">The size of the bytes.</param>
public sealed record MemoryFile(string Id, string Kind, string Name, string MimeType, long Size);
