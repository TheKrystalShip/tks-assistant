namespace TheKrystalShip.Llm.Models;

/// <summary>How a search found an entry.</summary>
public enum MemoryFound
{
    /// <summary>By its words.</summary>
    Words,

    /// <summary>By its meaning alone.</summary>
    Meaning,

    /// <summary>By both.</summary>
    Both,
}

/// <summary>One entry a search of the memory found, with the stretch of it that matched.</summary>
/// <param name="Memory">The entry as it stands.</param>
/// <param name="Excerpt">The words around the match, from the summary or the body, with the elided ends marked.</param>
/// <param name="Found">How the search found it.</param>
public sealed record MemoryMatch(MemoryRecord Memory, string Excerpt, MemoryFound Found = MemoryFound.Words);
