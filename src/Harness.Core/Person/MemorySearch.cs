using System.Globalization;
using System.Text;

using TheKrystalShip.Llm.Interfaces;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory found by meaning, through the host's embedder (<see cref="ITextEmbedder"/>): each entry's text is embedded
/// once, in the background, and a request is embedded when it is asked and compared with them. With no embedder, or none
/// ready, it finds nothing, and the search by words stands alone.
/// </summary>
/// <remarks>
/// An entry is embedded as its title and its text (a private entry by its title alone, its text being sealed), cut to
/// <see cref="DocumentChars"/>. The vector keeps the hash of what was embedded, so an entry whose text changed is embedded
/// again and one rewritten with the same text is not.
/// </remarks>
public sealed class MemorySearch(IMemoryStore memories, ITextEmbedder embedder)
{
    /// <summary>The most characters of an entry's text that are embedded.</summary>
    internal const int DocumentChars = 2000;

    /// <summary>
    /// The entries of <paramref name="plugin"/>'s for <paramref name="subject"/> whose meaning is nearest
    /// <paramref name="query"/>, closest first, at most <paramref name="limit"/>, each scoring at least
    /// <paramref name="floor"/> (the cosine of their vectors) and passing <paramref name="only"/> when one is given, so
    /// the limit counts the entries asked for; empty with no embedder ready.
    /// </summary>
    public async Task<IReadOnlyList<(MemoryRecord Memory, double Score)>> NearestAsync(
        string subject, string plugin, string query, int limit, double floor, CancellationToken cancellationToken,
        Func<MemoryRecord, bool>? only = null)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(query))
            return [];
        var asked = await embedder.EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, query.Trim()), cancellationToken);
        if (asked is null)
            return [];

        var vectors = await memories.VectorsAsync(subject, plugin, asked.Model, cancellationToken);
        var nearest = new List<(MemoryRecord, double)>();
        foreach (var (vector, score) in vectors
                     .Select(v => (Vector: v, Score: Cosine(asked.Vector, v.Vector)))
                     .Where(s => s.Score >= floor)
                     .OrderByDescending(s => s.Score))
        {
            // A vector of what an entry said before stands until the entry is embedded again; it is not a match for what
            // the entry says now.
            if (await memories.GetAsync(subject, plugin, vector.Key, cancellationToken) is not { } memory
                || TextHash(Document(memory)) != vector.TextHash
                || memory.Knowledge is { Draft: true }
                || only?.Invoke(memory) == false)
                continue;
            nearest.Add((memory, score));
            if (nearest.Count == limit)
                break;
        }

        return nearest;
    }

    /// <summary>
    /// Embeds up to <paramref name="limit"/> of the entries of <paramref name="plugin"/>'s for <paramref name="subject"/>
    /// that have no vector of what they say now, newest first; answers how many it embedded and how many still wait.
    /// Stops when the host's embedder is not ready, leaving the rest for later.
    /// </summary>
    public async Task<(int Embedded, int Waiting)> EmbedWaitingAsync(
        string subject, string plugin, int limit, CancellationToken cancellationToken)
    {
        var waiting = await WaitingAsync(subject, plugin, cancellationToken);
        var embedded = 0;
        foreach (var memory in waiting.Take(Math.Max(0, limit)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = Document(memory);
            if (await embedder.EmbedAsync(document, cancellationToken) is not { } made)
                break;
            if (await memories.SetVectorAsync(subject, plugin, new MemoryVector(memory.Key, made.Model, TextHash(document), made.Vector), cancellationToken))
                embedded++;
        }

        return (embedded, waiting.Count - embedded);
    }

    // The entries with no vector of the host's model of what they say now; the newest first.
    private async Task<IReadOnlyList<MemoryRecord>> WaitingAsync(string subject, string plugin, CancellationToken cancellationToken)
    {
        var standing = await memories.ListAsync(subject, plugin, cancellationToken);
        if (standing.Count == 0)
            return [];
        if (embedder.Model is not { } model)
            return [];

        var held = (await memories.VectorsAsync(subject, plugin, model, cancellationToken)).ToDictionary(v => v.Key, v => v.TextHash, StringComparer.Ordinal);
        // A draft of the agent's knowledge is searched by nobody, so it waits for its confirmation to be embedded.
        return [.. standing.Where(m => m.Knowledge is not { Draft: true } && (!held.TryGetValue(m.Key, out var hash) || hash != TextHash(Document(m))))];
    }

    /// <summary>
    /// The matches of a search by words and one by meaning as one list, best first: each entry ranked by the sum over the
    /// two lists of 1 / (60 + its place in that list) (reciprocal rank fusion), so an entry both find leads, and one only
    /// either finds still counts. An entry found by meaning alone shows the head of its text as its excerpt.
    /// </summary>
    internal static IReadOnlyList<MemoryMatch> Fuse(
        IReadOnlyList<MemoryMatch> byWords, IReadOnlyList<(MemoryRecord Memory, double Score)> byMeaning)
    {
        const double K = 60;
        var ranked = new Dictionary<string, (MemoryMatch Match, double Score)>(StringComparer.Ordinal);
        for (var i = 0; i < byWords.Count; i++)
        {
            var match = byWords[i];
            ranked[match.Memory.Key] = (match, 1 / (K + i + 1));
        }

        for (var i = 0; i < byMeaning.Count; i++)
        {
            var memory = byMeaning[i].Memory;
            ranked[memory.Key] = ranked.TryGetValue(memory.Key, out var found)
                ? (found.Match, found.Score + 1 / (K + i + 1))
                : (new MemoryMatch(memory, memory.Private || memory.Body.Length == 0 ? memory.Summary : memory.Body), 1 / (K + i + 1));
        }

        return [.. ranked.Values.OrderByDescending(r => r.Score).Select(r => r.Match)];
    }

    /// <summary>An entry as it is embedded: its title, and its text unless it is private.</summary>
    internal static EmbeddingInput Document(MemoryRecord memory)
    {
        var text = memory.Private || memory.Body.Length == 0 ? memory.Summary : memory.Body;
        return new EmbeddingInput(EmbeddingKinds.Document, text.Length > DocumentChars ? text[..DocumentChars] : text, memory.Summary);
    }

    /// <summary>A stable hash of what is embedded: FNV-1a over its title and text.</summary>
    internal static string TextHash(EmbeddingInput input)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"{input.Title}\n{input.Text}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    /// <summary>The cosine of two vectors; 0 when their lengths differ or either is all zeros.</summary>
    internal static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}
