namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Sampling defaults for the models whose id contains <see cref="Match"/>. A model family samples best
/// with settings of its own, and the id a server is launched with names the family
/// (<c>gemma4:12b</c>). Bound from <c>Llm:Sampling</c>, a list tried in order.
/// </summary>
public class ModelSamplingRule
{
    /// <summary>A substring of the model id, compared without regard to case. A blank one never matches.</summary>
    public string Match { get; set; } = "";

    /// <summary>Replaces <see cref="LlmBackendOptions.Temperature"/> for a matching model; unset keeps it.</summary>
    public double? Temperature { get; set; }

    /// <summary>Nucleus cut-off for a matching model; unset leaves the server's own.</summary>
    public double? TopP { get; set; }

    /// <summary>Top-k limit for a matching model; unset leaves the server's own.</summary>
    public int? TopK { get; set; }
}

/// <summary>
/// Picks the sampling rule a model id falls under. The first rule whose <see cref="ModelSamplingRule.Match"/>
/// the id contains applies; a model no rule matches samples with the backend's defaults.
/// </summary>
public static class SamplingTable
{
    public static ModelSamplingRule? For(LlmBackendOptions options)
    {
        foreach (var rule in options.Sampling)
        {
            if (!string.IsNullOrWhiteSpace(rule.Match)
                && options.Model.Contains(rule.Match, StringComparison.OrdinalIgnoreCase))
                return rule;
        }

        return null;
    }
}
