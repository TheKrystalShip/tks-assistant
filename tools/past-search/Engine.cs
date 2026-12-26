using System.Diagnostics;
using System.Text.Json;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>How a turn is written as an item of the index.</summary>
internal static class Forms
{
    /// <summary>The turn alone, with no title.</summary>
    public const string Bare = "bare";

    /// <summary>The turn, titled as its conversation is.</summary>
    public const string Titled = "titled";

    /// <summary>The turn, titled by its day and its conversation's title.</summary>
    public const string Dated = "dated";

    /// <summary>The turn under its title, opened by what the person wrote just before it.</summary>
    public const string Before = "before";

    /// <summary>The turn as the harness keeps it: an item of the engine's own kind for turns, titled as its conversation is.</summary>
    public const string Kept = "kept";

    /// <summary>What the person wrote, under its title, without the reply.</summary>
    public const string Said = "said";

    public static IReadOnlyList<string> All { get; } = [Bare, Titled, Dated, Before, Said, Kept];

    public static (string Title, string Text) Of(string form, Turn turn) => form switch
    {
        Bare => ("", $"{turn.Said}\n{turn.Reply}"),
        Titled or Kept => (turn.Title, $"{turn.Said}\n{turn.Reply}"),
        Dated => ($"{turn.Day} · {turn.Title}", $"{turn.Said}\n{turn.Reply}"),
        Before => (turn.Title, turn.Before is null ? $"{turn.Said}\n{turn.Reply}" : $"{turn.Before}\n{turn.Said}\n{turn.Reply}"),
        Said => (turn.Title, turn.Said),
        _ => throw new ArgumentException($"No form {form}.", nameof(form)),
    };
}

/// <summary>
/// Embeds through the server and keeps each vector in a file by its phrased text, so a run over texts embedded before
/// needs no model.
/// </summary>
internal sealed class KeptEmbedder(string file, Server? server) : ITextEmbedder
{
    private readonly Dictionary<string, float[]> _kept = File.Exists(file)
        ? JsonSerializer.Deserialize(File.ReadAllText(file), Json.Default.DictionaryStringSingleArray)!
        : [];

    public string? Model => "embeddinggemma-2-q8_0.gguf";

    /// <summary>How long the server took for each text asked for alone: a query's embedding.</summary>
    public List<double> QuerySeconds { get; } = [];

    public async Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
    {
        var missing = texts.Where(t => !_kept.ContainsKey(t)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            if (server is null)
                throw new InvalidOperationException($"{missing.Count} texts have no vector yet: run this once through model.sh embed.");
            var watch = Stopwatch.StartNew();
            var vectors = await server.EmbedAsync(missing);
            if (priority == EmbeddingPriority.Query)
                QuerySeconds.Add(watch.Elapsed.TotalSeconds);
            for (var i = 0; i < missing.Count; i++)
                _kept[missing[i]] = vectors[i];
        }

        return [.. texts.Select(t => _kept[t])];
    }

    public void Save() => File.WriteAllText(file, JsonSerializer.Serialize(_kept, Json.Default.DictionaryStringSingleArray));
}

/// <summary>
/// Way A: the turns as items of the embedding engine, searched by it, in an engine of its own on a scratch file. The form
/// <see cref="Forms.Kept"/> is written as the engine's own kind for turns, whose meaning is searched sentence by sentence; every other form
/// as a memory entry is, whose meaning is searched in passages under its title.
/// </summary>
internal sealed class PastIndex : IDisposable
{
    private static readonly ItemOwner Owner = new("nora", "past-search");
    private readonly string _folder;
    private readonly string _kind;
    private readonly EmbeddingEngine _engine;
    private readonly Dictionary<string, DateTime> _days;

    private PastIndex(string folder, string kind, EmbeddingEngine engine, Dictionary<string, DateTime> days) => (_folder, _kind, _engine, _days) = (folder, kind, engine, days);

    public static async Task<PastIndex> BuildAsync(TestSet set, string form, ITextEmbedder? embedder, double floor = 0)
    {
        var folder = Directory.CreateTempSubdirectory("tks-past-search-").FullName;
        var kind = form == Forms.Kept ? ItemKinds.ConversationTurn : ItemKinds.MemoryEntry;
        var engine = new EmbeddingEngine(new SqliteConnectionFactory(Path.Combine(folder, "index.db")), embedder, new EmbeddingOptions
        {
            PauseBetweenBatches = TimeSpan.Zero,
            EmbedBatchSize = 16,
            QueryTimeout = TimeSpan.FromMinutes(1),
            KindGates = new Dictionary<string, double> { [ItemKinds.ConversationTurn] = 0 },
            KindFloors = new Dictionary<string, double> { [ItemKinds.MemoryEntry] = floor },
            Floors = new Dictionary<FloorKey, double> { [new FloorKey("embeddinggemma-2/q8_0", 256, ItemKinds.MemoryEntry)] = floor },
        });
        foreach (var turn in set.Turns)
        {
            var (title, text) = Forms.Of(form, turn);
            await engine.PutItemAsync(new HostItem(kind, Owner, turn.Id, title, text) { Subject = turn.Conversation, At = new DateTimeOffset(turn.At, TimeSpan.Zero) });
        }

        if (embedder is not null)
        {
            var done = await engine.EmbedItemsAsync(Owner);
            if (done.Waiting > 0)
                throw new InvalidOperationException($"{done.Waiting} passages have no vector: {done.Stopped}");
        }

        return new PastIndex(folder, kind, engine, set.Turns.ToDictionary(t => t.Id, t => t.At, StringComparer.Ordinal));
    }

    /// <summary>
    /// The turns the engine finds, best first, each with its cosine to the text (0 where nothing is embedded), and how long the
    /// engine's search took. A day given keeps the turns of that day and after, or up to it.
    /// </summary>
    public async Task<(IReadOnlyList<Found> Found, double Seconds)> SearchAsync(
        string text, string caller, int limit, DateTime? from = null, DateTime? to = null, IReadOnlyCollection<string>? aside = null)
    {
        // The turns outside the days asked for are set aside before the limit, as the engine sets aside the entries a block shows.
        var outside = from is null && to is null ? aside ?? [] : _days.Where(d => d.Value.Date < (from ?? DateTime.MinValue).Date || d.Value.Date > (to ?? DateTime.MaxValue).Date)
            .Select(d => d.Key).ToList();
        var request = new HostSearchRequest(_kind, caller, Owner, text, limit) { Shown = outside };
        var watch = Stopwatch.StartNew();
        var hits = (await _engine.SearchItemsAsync(request)).Hits;
        var seconds = watch.Elapsed.TotalSeconds;
        var near = await NearestAsync(text);
        return ([.. hits.Select(h => new Found(h.Key, Math.Round(near.GetValueOrDefault(h.Key), 4), h.Found.ToString().ToLowerInvariant()))], seconds);
    }

    /// <summary>Every turn's cosine to the text.</summary>
    public async Task<IReadOnlyDictionary<string, double>> NearestAsync(string text) =>
        (await _engine.NearestItemsAsync(new HostSearchRequest(_kind, HostSearchCallers.Recall, Owner, text, 4096)))
            .Hits.ToDictionary(h => h.Key, h => h.Similarity, StringComparer.Ordinal);

    public void Dispose()
    {
        _engine.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
