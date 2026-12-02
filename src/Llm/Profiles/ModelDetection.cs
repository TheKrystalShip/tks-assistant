namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// What a backend can carry of a profile. A guard or a check the backend cannot carry is reported as not in force,
/// never dropped silently.
/// </summary>
/// <param name="LogitBias">Whether a request can bar tokens, which barring a family's tokens needs.</param>
/// <param name="TemplateProbe">Whether the served chat template can render a probe conversation, which detection needs.</param>
/// <param name="ReasoningContent">Whether a request can carry a tool round's reasoning as <c>reasoning_content</c>.</param>
public sealed record BackendMechanisms(bool LogitBias, bool TemplateProbe, bool ReasoningContent)
{
    /// <summary>A backend that carries none of them.</summary>
    public static BackendMechanisms None { get; } = new(false, false, false);
}

/// <summary>What a backend found when it inspected the model it serves.</summary>
/// <param name="Model">What identifies the served model (llama.cpp's model path), so a check runs again only when it changes; null when unknown.</param>
/// <param name="Family">The registered family whose probe markers the served template rendered; null when none did.</param>
/// <param name="Probed">Whether the probe ran. False when the backend has none or the server could not be asked.</param>
public sealed record ModelDetection(string? Model, string? Family, bool Probed)
{
    /// <summary>The detection of a backend that cannot probe, or a server that could not be asked.</summary>
    public static ModelDetection NotProbed { get; } = new(null, null, false);
}

/// <summary>Inspects the model a backend serves, from the model itself and never from its name.</summary>
public interface IModelDetector
{
    /// <summary>What the server's model is; a server that cannot be asked answers <see cref="ModelDetection.NotProbed"/>.</summary>
    Task<ModelDetection> DetectAsync(CancellationToken cancellationToken);
}

/// <summary>The detector of a backend that cannot inspect its model.</summary>
public sealed class NoModelDetector : IModelDetector
{
    public Task<ModelDetection> DetectAsync(CancellationToken cancellationToken) => Task.FromResult(ModelDetection.NotProbed);
}

/// <summary>
/// Which registered family a rendered probe belongs to: the family all of whose probe markers the rendering holds,
/// the one with the most markers when several do.
/// </summary>
public static class ProbeMatch
{
    public static string? FamilyOf(string rendered, IReadOnlyList<ModelFamily>? families = null) =>
        (families ?? ModelFamilies.All)
            .Select(f => (f.Family, Markers: f.Shared.LlamaCpp?.ProbeMarkers ?? []))
            .Where(f => f.Markers.Length > 0 && f.Markers.All(m => rendered.Contains(m, StringComparison.Ordinal)))
            .OrderByDescending(f => f.Markers.Length)
            .Select(f => f.Family)
            .FirstOrDefault();
}
