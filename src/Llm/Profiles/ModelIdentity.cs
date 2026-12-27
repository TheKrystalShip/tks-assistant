using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>How the declared family stands against what the backend detected.</summary>
public static class ModelDetections
{
    /// <summary>No check has run yet.</summary>
    public const string Unchecked = "unchecked";

    /// <summary>The backend cannot probe its model, or the server could not be asked: nothing is known either way.</summary>
    public const string Unknown = "unknown";

    /// <summary>The served template belongs to the declared family.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>A family is declared and the served template belongs to another family, or to none registered.</summary>
    public const string Mismatch = "mismatch";

    /// <summary>No family is declared and the served template belongs to a registered one.</summary>
    public const string Detected = "detected";

    /// <summary>No family is declared and the served template belongs to none registered.</summary>
    public const string Unrecognised = "unrecognised";
}

/// <summary>The harness's model as it stands: the profile it runs, what was declared and detected, and what is not in force.</summary>
/// <param name="Family">The profile's family.</param>
/// <param name="Variant">The profile's variant; null for the generic profile.</param>
/// <param name="BasePrompt">The profile's base prompt file.</param>
/// <param name="DeclaredFamily">The family <c>Llm:Family</c> names; null when none.</param>
/// <param name="DeclaredVariant">The variant <c>Llm:Variant</c> names; null when none.</param>
/// <param name="Detection">One of <see cref="ModelDetections"/>.</param>
/// <param name="DetectedFamily">The family the served template belongs to; null when none or unknown.</param>
/// <param name="CheckedAt">When the served model was last inspected; null before the first check.</param>
/// <param name="NotInForce">Each guard or setting the profile asks for that the backend does not carry.</param>
/// <param name="Problems">Each way the declaration could not be followed.</param>
public sealed record ModelIdentityReport(
    string Family,
    string? Variant,
    string BasePrompt,
    string? DeclaredFamily,
    string? DeclaredVariant,
    string Detection,
    string? DetectedFamily,
    DateTimeOffset? CheckedAt,
    IReadOnlyList<string> NotInForce,
    IReadOnlyList<string> Problems);

/// <summary>
/// Checks each model that is in use against its declared profile and keeps the outcome for the status. The profiles
/// themselves are resolved once, at startup (<see cref="ModelProfileSource"/>); a file the server serves under a model's name
/// that changes later is checked again and a mismatch is reported, and a new profile takes a restart.
/// </summary>
public sealed class ModelIdentity
{
    private readonly ModelProfileSource _source;
    private readonly IModelDetector _detector;
    private readonly ILogger<ModelIdentity> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly ConcurrentDictionary<ServedModel, ModelIdentityReport> _reports = new();
    private readonly Dictionary<ServedModel, string> _checked = [];

    public ModelIdentity(ModelProfileSource source, BackendMechanisms mechanisms, IModelDetector detector, ILogger<ModelIdentity> logger)
        : this(source, mechanisms, detector, logger, TimeProvider.System)
    {
    }

    internal ModelIdentity(ModelProfileSource source, BackendMechanisms mechanisms, IModelDetector detector, ILogger<ModelIdentity> logger, TimeProvider time)
    {
        _source = source;
        _detector = detector;
        _logger = logger;
        _time = time;

        foreach (var model in source.Models)
        {
            var notInForce = NotInForceOn(model, source.Provider, mechanisms);
            foreach (var line in notInForce)
                _logger.LogWarning("Model profile: {NotInForce}", line);

            var profile = model.Resolution.Profile;
            _reports[model] = new ModelIdentityReport(
                profile.Family, profile.Variant, profile.BasePrompt,
                model.Resolution.DeclaredFamily, model.Resolution.DeclaredVariant,
                mechanisms.TemplateProbe ? ModelDetections.Unchecked : ModelDetections.Unknown, null, null,
                notInForce, model.Problems);
        }
    }

    /// <summary>The identity of the model in use, as last checked.</summary>
    public ModelIdentityReport Report => _reports[_source.Current];

    /// <summary>
    /// Inspects the served model, unless the one last inspected is still served. Logs a mismatch as an error and a
    /// family detected without a declaration as a warning.
    /// </summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var model = _source.Current;
            var detection = await _detector.DetectAsync(cancellationToken).ConfigureAwait(false);
            var current = _reports[model];

            // A server that could not be asked tells nothing: a first check stays unknown, and a later one leaves the
            // answer about the model last inspected, which is inspected again once the server answers with another.
            if (!detection.Probed)
            {
                if (current.Detection == ModelDetections.Unchecked)
                    _reports[model] = current with { Detection = ModelDetections.Unknown, CheckedAt = _time.GetUtcNow() };
                return;
            }

            if (detection.Model is not null && _checked.GetValueOrDefault(model) == detection.Model)
                return;

            var declared = model.Resolution.DeclaredFamily;
            var outcome = (declared, detection.Family) switch
            {
                (not null, { } found) when string.Equals(declared, found, StringComparison.OrdinalIgnoreCase) => ModelDetections.Confirmed,
                (not null, _) => ModelDetections.Mismatch,
                (null, not null) => ModelDetections.Detected,
                (null, null) => ModelDetections.Unrecognised,
            };

            switch (outcome)
            {
                case ModelDetections.Confirmed:
                    _logger.LogInformation("The served model's template is {Family}'s, as declared", detection.Family);
                    break;
                case ModelDetections.Mismatch:
                    _logger.LogError(
                        "Llm:Family declares {Declared}, but the served model's template is {Detected}; the {Declared} profile stays in force until the declaration is corrected and the harness restarted",
                        declared, detection.Family ?? "no registered family's", declared);
                    break;
                case ModelDetections.Detected:
                    _logger.LogWarning(
                        "No model family is declared; the served model's template is {Detected}'s. Declare Llm:Family and Llm:Variant to run its profile; the generic profile is in force",
                        detection.Family);
                    break;
                default:
                    _logger.LogInformation("No model family is declared, and the served model's template is no registered family's; the generic profile is in force");
                    break;
            }

            if (detection.Model is not null)
                _checked[model] = detection.Model;
            _reports[model] = current with { Detection = outcome, DetectedFamily = detection.Family, CheckedAt = _time.GetUtcNow() };
        }
        finally
        {
            _checking.Release();
        }
    }

    private static List<string> NotInForceOn(ServedModel model, LlmProvider provider, BackendMechanisms mechanisms)
    {
        var lines = new List<string>();
        var profile = model.Resolution.Profile;
        var dialect = model.Dialect;

        if (profile.Family != ModelFamilies.GenericId && !dialect.Registered)
            lines.Add($"{profile.Family} registers no dialect for {provider}; the generic one is used there.");

        if (dialect.BarredTokensWithoutThinking.Count > 0 && !mechanisms.LogitBias)
            lines.Add($"Barring {string.Join(", ", dialect.BarredTokensWithoutThinking)} after the person's message needs logit bias, which {provider} does not carry.");

        if (dialect.BarredTokensWithoutTools.Count > 0 && !mechanisms.LogitBias)
            lines.Add($"Barring {string.Join(", ", dialect.BarredTokensWithoutTools)} on a request with its tools off needs logit bias, which {provider} does not carry.");

        if (dialect.ReasoningReplay == ReasoningReplay.ReasoningContent && !mechanisms.ReasoningContent)
            lines.Add($"Replaying a tool round's reasoning as reasoning_content needs a backend that sends it, which {provider} is not.");

        return lines;
    }
}
