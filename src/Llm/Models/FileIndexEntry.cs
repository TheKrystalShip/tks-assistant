namespace TheKrystalShip.Llm.Models;

/// <summary>One file of an index (<see cref="Interfaces.IFileIndexStore"/>): what the mount said of it, and what was read from it.</summary>
/// <param name="Path">The file, relative to its mount.</param>
/// <param name="Version">The file's version as the mount gave it.</param>
/// <param name="Kind">What the file is (<c>picture</c>, <c>document</c>, <c>file</c>, <c>video</c> or <c>other</c>).</param>
/// <param name="MimeType">The media type, when the mount knows it.</param>
/// <param name="Day">The day, <c>yyyy-MM-dd</c>, when known.</param>
/// <param name="Place">The place, when known.</param>
/// <param name="Size">The size in bytes, when known.</param>
/// <param name="Text">A document's own text, or a picture's description.</param>
/// <param name="TextBy">Who wrote <see cref="Text"/>: <c>document</c>, <c>reader</c>, <c>person</c> or <c>none</c>; null while nothing has.</param>
/// <param name="TextModel">The model that wrote a description, when a reader did.</param>
/// <param name="EmbedHash">The hash of what the row's text vector is made from, which a vector must carry to stand for the row now.</param>
/// <param name="TextAt">When the row's text was written, by a reader or the person; null for a document's own text.</param>
/// <param name="Failed">The version a pass could not read or embed the file at; the passes leave it until the file changes or is asked for again.</param>
public sealed record FileIndexEntry(
    string Path, string Version, string Kind, string? MimeType = null, string? Day = null, string? Place = null, long? Size = null,
    string? Text = null, string? TextBy = null, string? TextModel = null, string? EmbedHash = null, string? Failed = null,
    DateTimeOffset? TextAt = null);

/// <summary>A row's vector under one embedding model, and the hash of what it was made from.</summary>
public sealed record FileVector(string Path, string Model, string TextHash, float[] Vector);
