using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// The one place the harness's model profile is resolved, once, at startup. Everything that varies by model reads it
/// from here: the request builders their sampling and dialect, the prompt composer its base prompt.
/// </summary>
public sealed class ModelProfileSource
{
    /// <summary>Resolves the profile the backend options declare, and logs what the resolution found.</summary>
    public ModelProfileSource(
        IOptions<LlmBackendOptions> options, IEnumerable<ISchemaProjection> projections, ILogger<ModelProfileSource> logger)
        : this(options.Value.Provider, ModelProfileResolver.Resolve(options.Value.Family, options.Value.Variant, options.Value.Profile), projections)
    {
        foreach (var problem in Problems)
            logger.LogError("Model profile: {Problem}", problem);

        logger.LogInformation(
            "Model profile {Profile} on {Provider}, declared as {Declared}: base prompt {BasePrompt}, schema projection {Projection}",
            Profile.Name, Provider, Resolution.DeclaredFamily is null ? "nothing" : $"{Resolution.DeclaredFamily} {Resolution.DeclaredVariant}".Trim(),
            Profile.BasePrompt, Projection.Name);
    }

    private ModelProfileSource(LlmProvider provider, ModelProfileResolution resolution, IEnumerable<ISchemaProjection> projections)
    {
        Provider = provider;
        Resolution = resolution;
        Dialect = resolution.Profile.DialectFor(provider);

        var problems = new List<string>(resolution.Problems);
        // A host's own projections come first; the built-in ones are always known, so a profile that names one resolves
        // the same in a host and in a source made outside one.
        var named = projections.Concat(BuiltInProjections)
            .FirstOrDefault(p => string.Equals(p.Name, Dialect.SchemaProjection, StringComparison.Ordinal));
        if (named is null && Dialect.SchemaProjection != PassthroughSchemaProjection.ProjectionName)
            problems.Add($"The profile names the schema projection {Dialect.SchemaProjection}, which is not registered; schemas go out as declared.");

        Projection = named ?? PassthroughSchemaProjection.Instance;
        Problems = problems;
    }

    /// <summary>The projections every source knows, whether or not a host registered them.</summary>
    private static readonly ISchemaProjection[] BuiltInProjections =
        [PassthroughSchemaProjection.Instance, Gemma4NativeSchemaProjection.Instance];

    /// <summary>A source for <paramref name="resolution"/> on <paramref name="provider"/>, for a host or test that resolved it itself.</summary>
    public static ModelProfileSource Of(ModelProfileResolution resolution, LlmProvider provider = LlmProvider.LlamaCpp, params ISchemaProjection[] projections) =>
        new(provider, resolution, projections);

    /// <summary>A source for the declared family and variant on <paramref name="provider"/>.</summary>
    public static ModelProfileSource Declared(string? family, string? variant, LlmProvider provider = LlmProvider.LlamaCpp, params ISchemaProjection[] projections) =>
        new(provider, ModelProfileResolver.Resolve(family, variant, null), projections);

    /// <summary>The generic profile on <paramref name="provider"/>.</summary>
    public static ModelProfileSource Generic(LlmProvider provider = LlmProvider.LlamaCpp) => Declared(null, null, provider);

    /// <summary>The backend the profile runs on.</summary>
    public LlmProvider Provider { get; }

    /// <summary>The resolution: the profile and what was declared.</summary>
    public ModelProfileResolution Resolution { get; }

    /// <summary>The profile.</summary>
    public ModelProfile Profile => Resolution.Profile;

    /// <summary>How the backend renders the family.</summary>
    public Dialect Dialect { get; }

    /// <summary>The schema projection the dialect names.</summary>
    public ISchemaProjection Projection { get; }

    /// <summary>Each way the declaration could not be followed.</summary>
    public IReadOnlyList<string> Problems { get; }
}
