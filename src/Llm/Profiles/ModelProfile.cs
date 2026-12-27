using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// What the harness runs a model with: the resolved values of its family, variant and the host's overrides. Code that
/// varies by model reads these fields and never the model's name. Authority: the Harness Model Layers page.
/// </summary>
/// <param name="Family">The model family, such as <c>gemma4</c>, or <see cref="ModelFamilies.GenericId"/>.</param>
/// <param name="Variant">The variant within the family, such as <c>12b</c>; null for the generic profile.</param>
/// <param name="BasePrompt">The base prompt file.</param>
/// <param name="Temperature">Sampling temperature.</param>
/// <param name="TopP">Nucleus cut-off; null leaves the server's own.</param>
/// <param name="TopK">Top-k limit; null leaves the server's own.</param>
/// <param name="LlamaCpp">How llama.cpp renders the family.</param>
/// <param name="Ollama">How Ollama renders the family.</param>
/// <param name="LiteRtLm">How the LiteRT-LM engine renders the family.</param>
public sealed record ModelProfile(
    string Family,
    string? Variant,
    string BasePrompt,
    double Temperature,
    double? TopP,
    int? TopK,
    Dialect LlamaCpp,
    Dialect Ollama,
    Dialect LiteRtLm)
{
    /// <summary>What people call the model, such as <c>Gemma 4 12B</c>; null when its registration does not say.</summary>
    public string? Title { get; init; }

    /// <summary>How <paramref name="provider"/> renders the family.</summary>
    public Dialect DialectFor(LlmProvider provider) => provider switch
    {
        LlmProvider.Ollama => Ollama,
        LlmProvider.LiteRtLm => LiteRtLm,
        _ => LlamaCpp,
    };

    /// <summary>The family and variant as the log names them: <c>gemma4 12b</c>, or <c>generic</c>.</summary>
    public string Name => Variant is null ? Family : $"{Family} {Variant}";
}

/// <summary>
/// How one backend renders a family, resolved.
/// </summary>
/// <param name="SchemaProjection">The schema projection's registered name.</param>
/// <param name="ThinkingTemplateKwarg">The chat-template variable that turns reasoning on; null sends none.</param>
/// <param name="BarredTokensWithoutThinking">Tokens barred after a person's message when reasoning is off.</param>
/// <param name="BarredTokensWithoutTools">Tokens barred on a request whose tool choice is <c>none</c>.</param>
/// <param name="LaterSystemMessages">How a system message after the first is sent.</param>
/// <param name="ReasoningReplay">How the reasoning of the turn's earlier tool rounds goes back to the model.</param>
/// <param name="ProbeMarkers">What proves the served template belongs to the family; empty when it cannot be detected.</param>
/// <param name="Registered">Whether the family registers a dialect for this backend; false runs the generic one.</param>
public sealed record Dialect(
    string SchemaProjection,
    string? ThinkingTemplateKwarg,
    IReadOnlyList<string> BarredTokensWithoutThinking,
    IReadOnlyList<string> BarredTokensWithoutTools,
    LaterSystemMessages LaterSystemMessages,
    ReasoningReplay ReasoningReplay,
    IReadOnlyList<string> ProbeMarkers,
    bool Registered)
{
    /// <summary>The chat-template variable that keeps reasoning past a tool's picture; null sends none.</summary>
    public string? KeepThinkingTemplateKwarg { get; init; }

    /// <summary>The size every picture is scaled to before it is sent; null sends pictures as they are.</summary>
    public PictureBudget? Pictures { get; init; }
}
