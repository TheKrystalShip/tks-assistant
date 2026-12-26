using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory searched and embedded through tks-embedding's engine (<see cref="MemoryIndex"/>): each caller's search
/// reads an owner's entries by their words, their meaning or both as its policy says, and an entry's passages are
/// embedded in the background, newest first. With no embedder, or none ready, every search goes by words alone.
/// </summary>
public sealed class MemorySearch(IMemoryStore memories, EmbeddingEngine engine) : IMemoryFinder
{
    public async Task<IReadOnlyList<MemoryMatch>> FindAsync(MemoryFind find, CancellationToken cancellationToken = default) =>
        (await SearchAsync(find, cancellationToken)).Matches;

    /// <summary>The matches, and whether meaning took part: false when the words alone were searched, so an entry in other words was not looked for.</summary>
    public async Task<(IReadOnlyList<MemoryMatch> Matches, bool ByMeaning)> SearchAsync(MemoryFind find, CancellationToken cancellationToken = default)
    {
        if (find.Limit <= 0 || string.IsNullOrWhiteSpace(find.Text) || string.IsNullOrEmpty(find.Person) || string.IsNullOrEmpty(find.Agent)
            || MemoryOwners.IsKnowledge(find.Person))
            return ([], true);

        var result = await engine.SearchItemsAsync(
            new HostSearchRequest(MemoryIndex.Kind(find.Person), find.Caller, new ItemOwner(find.Person, find.Agent), find.Text.Trim(), find.Limit)
            {
                Shown = find.Shown,
                Replayed = find.Replayed,
            },
            cancellationToken);
        var matches = new List<MemoryMatch>(result.Hits.Count);
        foreach (var hit in result.Hits)
        {
            // The index and the store commit together.
            if (await memories.GetAsync(find.Person, find.Agent, hit.Key, cancellationToken) is { } memory)
                matches.Add(new MemoryMatch(memory, hit.Excerpt, hit.Found switch
                {
                    Provenance.Both => MemoryFound.Both,
                    Provenance.Meaning => MemoryFound.Meaning,
                    _ => MemoryFound.Words,
                }));
        }

        return (matches, result.ByMeaning);
    }

    /// <summary>
    /// Embeds up to <paramref name="limit"/> of the passages of <paramref name="subject"/>'s entries of
    /// <paramref name="plugin"/>'s that wait for a vector, newest first; answers how many it embedded and how many still
    /// wait. Stops when the embedder is not ready, leaving the rest for later; a <paramref name="limit"/> of 0 only counts.
    /// </summary>
    public async Task<(int Embedded, int Waiting)> EmbedWaitingAsync(string subject, string plugin, int limit, CancellationToken cancellationToken)
    {
        var owner = new ItemOwner(subject, plugin);
        if (limit <= 0)
            return (0, engine.ItemsWaiting(owner, ItemKinds.MemoryEntry));
        var result = await engine.EmbedItemsAsync(owner, limit, ItemKinds.MemoryEntry, cancellationToken);
        return (result.Embedded, result.Waiting);
    }

    /// <summary>Embeds every owner's passages that wait for a vector, newest first, until none waits or the embedder stops.</summary>
    public async Task<(int Embedded, int Waiting)> EmbedAllWaitingAsync(CancellationToken cancellationToken)
    {
        var result = await engine.EmbedItemsAsync(cancellationToken: cancellationToken);
        return (result.Embedded, result.Waiting);
    }
}
