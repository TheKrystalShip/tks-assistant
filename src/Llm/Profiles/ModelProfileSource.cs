using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// The models the harness can answer with, each with its profile resolved once, at startup, and the one in use. Everything
/// that varies by model reads it from here when it needs it: the backend's classes the model they name, the request builders
/// their sampling and dialect, the prompt composer its base prompt.
/// </summary>
/// <remarks>
/// The one in use changes only while nothing is asked of the server (<see cref="Backends.Scheduling.ModelSwitch"/>), so all that
/// one turn reads here is of one model. A value kept from one read to the next is kept with the model it is of.
/// </remarks>
public sealed class ModelProfileSource
{
    private ServedModel _current;

    /// <summary>Resolves the profiles the backend options declare, and logs what the resolution found.</summary>
    public ModelProfileSource(
        IOptions<LlmBackendOptions> options, IEnumerable<ISchemaProjection> projections, ILogger<ModelProfileSource> logger)
        : this(options.Value.Provider, Declared(options.Value, [.. projections]))
    {
        foreach (var model in Models)
        {
            foreach (var problem in model.Problems)
                logger.LogError("Model profile of {Model}: {Problem}", model.Id, problem);

            var (profile, resolution) = (model.Resolution.Profile, model.Resolution);
            logger.LogInformation(
                "Model {Model} runs the profile {Profile} on {Provider}, declared as {Declared}: base prompt {BasePrompt}, schema projection {Projection}",
                model.Id, profile.Name, Provider, resolution.DeclaredFamily is null ? "nothing" : $"{resolution.DeclaredFamily} {resolution.DeclaredVariant}".Trim(),
                profile.BasePrompt, model.Projection.Name);
        }
    }

    private ModelProfileSource(LlmProvider provider, IReadOnlyList<ServedModel> models)
    {
        Provider = provider;
        Models = models;
        _current = models[0];
    }

    private static IReadOnlyList<ServedModel> Declared(LlmBackendOptions options, ISchemaProjection[] projections)
    {
        // A host's own projections come first; the built-in ones are always known, so a profile that names one resolves
        // the same in a host and in a source made outside one.
        ISchemaProjection[] known = [.. projections, .. BuiltInProjections];
        List<ModelChoiceOptions> choices = options.Provider == LlmProvider.LlamaCpp ? options.Choices : [];
        if (choices.Any(c => string.IsNullOrWhiteSpace(c.Model)))
            throw new InvalidOperationException("Every entry of Llm:Choices names its Model.");
        return
        [
            new ServedModel(options.Model, options.Provider, ModelProfileResolver.Resolve(options.Family, options.Variant, options.Profile), known),
            .. choices.Where(c => c.Model != options.Model).DistinctBy(c => c.Model)
                .Select(c => new ServedModel(c.Model, options.Provider, ModelProfileResolver.Resolve(c.Family, c.Variant, c.Profile), known)),
        ];
    }

    /// <summary>The projections every source knows, whether or not a host registered them.</summary>
    private static readonly ISchemaProjection[] BuiltInProjections =
        [PassthroughSchemaProjection.Instance, Gemma4NativeSchemaProjection.Instance];

    /// <summary>A source for <paramref name="resolution"/> on <paramref name="provider"/>, for a host or test that resolved it itself.</summary>
    public static ModelProfileSource Of(ModelProfileResolution resolution, LlmProvider provider = LlmProvider.LlamaCpp, params ISchemaProjection[] projections) =>
        new(provider, [new ServedModel(null, provider, resolution, [.. projections, .. BuiltInProjections])]);

    /// <summary>A source for the declared family and variant on <paramref name="provider"/>.</summary>
    public static ModelProfileSource Declared(string? family, string? variant, LlmProvider provider = LlmProvider.LlamaCpp, params ISchemaProjection[] projections) =>
        Of(ModelProfileResolver.Resolve(family, variant, null), provider, projections);

    /// <summary>The generic profile on <paramref name="provider"/>.</summary>
    public static ModelProfileSource Generic(LlmProvider provider = LlmProvider.LlamaCpp) => Declared(null, null, provider);

    /// <summary>The backend the profiles run on.</summary>
    public LlmProvider Provider { get; }

    /// <summary>Every model a conversation can be answered by; the first is the one it begins with.</summary>
    public IReadOnlyList<ServedModel> Models { get; }

    /// <summary>The model in use.</summary>
    public ServedModel Current => Volatile.Read(ref _current);

    /// <summary>The model a conversation begins with.</summary>
    public ServedModel Default => Models[0];

    /// <summary>The model named <paramref name="id"/>, or the one a conversation begins with when there is none of that name.</summary>
    public ServedModel Find(string? id) => Models.FirstOrDefault(m => m.Id == id) ?? Default;

    /// <summary>Puts another of <see cref="Models"/> in use.</summary>
    internal void Use(ServedModel model) => Volatile.Write(ref _current, model);

    /// <summary>The resolution of the model in use.</summary>
    public ModelProfileResolution Resolution => Current.Resolution;

    /// <summary>The profile of the model in use.</summary>
    public ModelProfile Profile => Current.Resolution.Profile;

    /// <summary>How the backend renders the family of the model in use.</summary>
    public Dialect Dialect => Current.Dialect;

    /// <summary>The schema projection of the model in use.</summary>
    public ISchemaProjection Projection => Current.Projection;

    /// <summary>Each way the declaration of the model in use could not be followed.</summary>
    public IReadOnlyList<string> Problems => Current.Problems;
}
