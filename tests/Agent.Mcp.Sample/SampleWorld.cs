using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp.Sample;

/// <summary>The recipe book the sample's tools work on, and a record of what they changed.</summary>
public sealed class SampleWorld(AgentEventHub events)
{
    /// <summary>How soon a copying of recipes into the book is over, while one runs.</summary>
    public TimeSpan? Copying { get; set; }

    /// <summary>How far the dish in the oven is, while one is.</summary>
    public WatchedProgress? Oven { get; set; }

    /// <summary>What the last count was called with.</summary>
    public CallMeta? CountedFor { get; set; }

    private readonly object _gate = new();
    private readonly List<(long Seq, string Recipe, string Cook)> _kitchenLog = [];
    private readonly Dictionary<string, Recipe> _recipes = new(StringComparer.Ordinal)
    {
        ["pancakes"] = new("pancakes", "Pancakes", "american"),
        ["ramen"] = new("ramen", "Ramen", "japanese"),
        ["carbonara"] = new("carbonara", "Carbonara", "italian"),
    };

    /// <summary>The recipes whose title or id holds <paramref name="query"/>, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<Recipe> Search(string query, int limit)
    {
        lock (_gate)
        {
            return [.. _recipes.Values
                .Where(r => r.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || r.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Id, StringComparer.Ordinal)
                .Take(limit)];
        }
    }

    public IReadOnlyList<Recipe> Cuisine(string cuisine)
    {
        lock (_gate)
            return [.. _recipes.Values.Where(r => r.Cuisine == cuisine).OrderBy(r => r.Id, StringComparer.Ordinal)];
    }

    public int Count()
    {
        lock (_gate)
            return _recipes.Count;
    }

    public Recipe? Find(string id)
    {
        lock (_gate)
            return _recipes.GetValueOrDefault(id);
    }

    private readonly Dictionary<string, (string Text, int Version)> _notebook = new(StringComparer.Ordinal)
    {
        ["pancakes.md"] = ("# Pancakes\nflour 200 g\nmilk 300 ml\neggs 2\n", 1),
        ["shopping/list.txt"] = ("eggs\nmilk\n", 1),
        ["kitchen.md"] = ("Kept by the kitchen.\n", 1),
    };

    /// <summary>The notebook's pages by path, each with its text and version.</summary>
    public IReadOnlyDictionary<string, (string Text, int Version)> Notebook()
    {
        lock (_gate)
            return new Dictionary<string, (string Text, int Version)>(_notebook, StringComparer.Ordinal);
    }

    /// <summary>
    /// The pages no listing or search of the notebook shows, by path, each with its text: they are read by whoever names them.
    /// </summary>
    public Dictionary<string, string> Unlisted { get; } = new(StringComparer.Ordinal);

    /// <summary>Takes a page out of the notebook.</summary>
    public void RemovePage(string path)
    {
        lock (_gate)
            _notebook.Remove(path);
    }

    /// <summary>
    /// Writes a page, unless <paramref name="version"/> is given and the page is no longer that version; answers the new
    /// version, or null when nothing was written.
    /// </summary>
    public int? WritePage(string path, string text, string? version)
    {
        lock (_gate)
        {
            var current = _notebook.TryGetValue(path, out var page) ? page.Version : 0;
            if (version is not null && version != "v" + current)
                return null;
            _notebook[path] = (text, current + 1);
            return current + 1;
        }
    }

    /// <summary>The notebook's files that are not text (a photo of a dish, a scanned menu), by path: kind, media type and bytes.</summary>
    public Dictionary<string, (string Kind, string MimeType, byte[] Bytes)> Media { get; } = new(StringComparer.Ordinal);

    private readonly Dictionary<string, RecipeImport> _imports = new(StringComparer.Ordinal);

    /// <summary>Begins an import, or adds <paramref name="book"/> to the one named <paramref name="id"/> while it stands.</summary>
    public RecipeImport Import(string id, string book, string owner = "")
    {
        lock (_gate)
        {
            if (!_imports.TryGetValue(id, out var import) || import.Stopped)
                _imports[id] = import = new RecipeImport(id, owner);
            import.Books.Add(new ImportedBook(book));
            return import;
        }
    }

    /// <summary>An import as it stands; null when there is none of that id.</summary>
    public RecipeImport? ImportOf(string id)
    {
        lock (_gate)
            return _imports.GetValueOrDefault(id);
    }

    /// <summary>The import goes by another title from now on.</summary>
    public void NameImport(string id, string title)
    {
        lock (_gate)
            _imports[id].Title = title;
    }

    /// <summary>The import is deleted: nobody reads how it stood.</summary>
    public void DeleteImport(string id)
    {
        lock (_gate)
            _imports.Remove(id);
    }

    /// <summary>A book of an import ends: read, or failed.</summary>
    public void EndBook(string id, string book, bool failed = false)
    {
        lock (_gate)
        {
            var import = _imports[id];
            var ended = import.Books.Last(b => b.Name == book);
            ended.State = failed ? "failed: the file is damaged" : "read";
            ended.EndedAt = ++import.Ends;
        }
    }

    /// <summary>Whether undoing a rename asks the person first.</summary>
    public bool UndoAsks { get; set; }

    /// <summary>The provenance the last search arrived with.</summary>
    public CallMeta? ObservedCall { get; set; }

    /// <summary>The bearer token the last read of the kitchen log arrived with, which the upstream took as the reader's own.</summary>
    public string? LastReader { get; private set; }

    /// <summary>Records that a recipe was cooked. The kitchen log is read by a poll, never published.</summary>
    public void Cook(string recipe, string cook)
    {
        lock (_gate)
            _kitchenLog.Add((_kitchenLog.Count + 1, recipe, cook));
    }

    /// <summary>
    /// The kitchen log after <paramref name="after"/>, read as the holder of <paramref name="bearer"/>. A reader who may not
    /// edit is refused by the upstream: it answers nothing, and the position it was asked after.
    /// </summary>
    public (IReadOnlyList<(long Seq, string Recipe, string Cook)> Entries, long Head, bool More) ReadKitchenLog(
        string bearer, bool mayRead, long? after, int max)
    {
        lock (_gate)
        {
            LastReader = bearer;
            if (!mayRead)
                return ([], after ?? _kitchenLog.Count, false);
            var head = _kitchenLog.Count;
            if (after is null)
                return ([], head, false);
            var found = _kitchenLog.Where(e => e.Seq > after).Take(max).ToList();
            return (found, found.Count == 0 ? Math.Min(after.Value, head) : found[^1].Seq, found.Count > 0 && found[^1].Seq < head);
        }
    }

    /// <summary>Adds a recipe and publishes <c>recipe.added</c>; the recipe's id is the occurrence's event id.</summary>
    public void Add(Recipe recipe)
    {
        lock (_gate)
            _recipes[recipe.Id] = recipe;
        events.Publish("recipe.added", new RecipeAdded(recipe.Id, recipe.Title, recipe.Cuisine), eventId: "added-" + recipe.Id);
    }

    public bool Delete(string id)
    {
        bool removed;
        lock (_gate)
            removed = _recipes.Remove(id);
        if (removed)
            events.Publish("recipe.deleted", new RecipeDeleted(id));
        return removed;
    }

    /// <summary>Gives a recipe a new title and returns the one it had, or null when the recipe does not exist.</summary>
    public string? Rename(string id, string title)
    {
        lock (_gate)
        {
            if (!_recipes.TryGetValue(id, out var recipe))
                return null;
            _recipes[id] = recipe with { Title = title };
            return recipe.Title;
        }
    }
}

/// <summary>Recipe books read into the sample's book one after another, which goes on after the call that began it.</summary>
public sealed class RecipeImport(string id, string owner)
{
    /// <summary>Whose import it is: nobody else reads how it stands.</summary>
    public string Owner { get; } = owner;
    public string Id { get; } = id;
    public string Title { get; set; } = $"Import {id}";
    public List<ImportedBook> Books { get; } = [];

    /// <summary>How many of its books have ended, which numbers each end.</summary>
    public int Ends { get; set; }

    /// <summary>Whether the person stopped it.</summary>
    public bool Stopped { get; set; }
}

public sealed class ImportedBook(string name)
{
    public string Name { get; } = name;
    public string State { get; set; } = "being read";
    public int? EndedAt { get; set; }
}

public sealed record Recipe(string Id, string Title, string Cuisine);
