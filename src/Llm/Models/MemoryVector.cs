namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The vector of a memory entry: <see cref="Key"/>'s text as <see cref="Model"/> embedded it, and <see cref="TextHash"/>, the
/// hash of the text embedded, which tells a vector of what the entry says now from one of what it said before.
/// </summary>
public sealed record MemoryVector(string Key, string Model, string TextHash, float[] Vector);
