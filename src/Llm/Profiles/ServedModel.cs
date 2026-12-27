using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>A model the server can answer with, and the profile it runs on.</summary>
public sealed class ServedModel
{
    internal ServedModel(string? id, LlmProvider provider, ModelProfileResolution resolution, IReadOnlyList<ISchemaProjection> projections)
    {
        Id = id;
        Resolution = resolution;
        Dialect = resolution.Profile.DialectFor(provider);

        var problems = new List<string>(resolution.Problems);
        var named = projections.FirstOrDefault(p => string.Equals(p.Name, Dialect.SchemaProjection, StringComparison.Ordinal));
        if (named is null && Dialect.SchemaProjection != PassthroughSchemaProjection.ProjectionName)
            problems.Add($"The profile names the schema projection {Dialect.SchemaProjection}, which is not registered; schemas go out as declared.");

        Projection = named ?? PassthroughSchemaProjection.Instance;
        Problems = problems;
    }

    /// <summary>The name the server knows it by; null for a profile resolved without a server's model.</summary>
    public string? Id { get; }

    /// <summary>What people call it; its id where the profile has no title.</summary>
    public string Name => Resolution.Profile.Title ?? Id ?? "";

    /// <summary>The resolution: the profile and what was declared.</summary>
    public ModelProfileResolution Resolution { get; }

    /// <summary>How the backend renders the family.</summary>
    public Dialect Dialect { get; }

    /// <summary>The schema projection the dialect names.</summary>
    public ISchemaProjection Projection { get; }

    /// <summary>Each way the declaration could not be followed.</summary>
    public IReadOnlyList<string> Problems { get; }
}
