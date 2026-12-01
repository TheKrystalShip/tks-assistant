namespace TheKrystalShip.Agent.Mcp.Sample;

/// <summary>The recipe book the sample's tools work on, and a record of what they changed.</summary>
public sealed class SampleWorld(AgentEventHub events)
{
    private readonly object _gate = new();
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

public sealed record Recipe(string Id, string Title, string Cuisine);
