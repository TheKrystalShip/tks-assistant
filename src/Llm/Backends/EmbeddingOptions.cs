namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// The embedding model a host serves beside the language model, which finds the memory by meaning: a llama-server in
/// router mode that loads it with <c>--embedding</c>. Bound from <c>Llm:Embedding</c>. With no <see cref="Endpoint"/> or no
/// <see cref="Model"/> the host has no embedding model, and the memory is searched by its words alone.
/// </summary>
/// <remarks>
/// The two formats are the model's own, from its card; the defaults are EmbeddingGemma 2's, the model the floor
/// <c>Harness:MemoryMatchFloor</c> is measured for. Another model takes its own formats and its own floor.
/// </remarks>
public sealed class EmbeddingOptions
{
    public const string Section = "Llm:Embedding";

    /// <summary>Whether <paramref name="configuration"/> names an embedding server and its model.</summary>
    public static bool IsConfigured(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        return !string.IsNullOrWhiteSpace(section[nameof(Endpoint)]) && !string.IsNullOrWhiteSpace(section[nameof(Model)]);
    }

    /// <summary>Base URL of the embedding server; blank for none.</summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// The model's name on the router (its file name without the extension, in a models directory). Vectors are kept under
    /// it, so another model makes every entry wait to be embedded again rather than be compared across models.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>Bearer token, when the server was started with <c>--api-key</c>; blank sends none.</summary>
    public string? ApiKey { get; set; }

    /// <summary>A query as the model reads it; <c>{text}</c> is the words asked with.</summary>
    public string QueryFormat { get; set; } = "task: search result | query: {text}";

    /// <summary>A document as the model reads it; <c>{title}</c> is its title (<c>none</c> without one), <c>{text}</c> its text.</summary>
    public string DocumentFormat { get; set; } = "title: {title} | text: {text}";

    /// <summary>
    /// The most characters of a text that are embedded, so a long message stays inside the server's batch (its
    /// <c>--ubatch-size</c>, which an embedding of a non-causal model must fit in whole).
    /// </summary>
    public int MaxInputChars { get; set; } = 2000;

    /// <summary>How long an embedding may take before the memory is searched by its words alone for that message.</summary>
    public int TimeoutSeconds { get; set; } = 5;
}
