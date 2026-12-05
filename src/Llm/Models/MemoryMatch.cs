namespace TheKrystalShip.Llm.Models;

/// <summary>One entry a search of the memory found, with the stretch of it that matched.</summary>
/// <param name="Memory">The entry as it stands.</param>
/// <param name="Excerpt">The words around the match, from the summary or the body, with the elided ends marked.</param>
public sealed record MemoryMatch(MemoryRecord Memory, string Excerpt);
