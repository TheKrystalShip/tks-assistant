using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// The embedding model a llama-server serves in router mode (<see cref="EmbeddingOptions"/>): a text is phrased as the model
/// expects a query or a document, cut to <see cref="EmbeddingOptions.MaxInputChars"/>, embedded through
/// <c>POST /v1/embeddings</c> under the model's name, and normalised. The router loads the model for a request when it is
/// not loaded, and <see cref="UnloadAsync"/> lets it go, so whoever shares the card can have it back.
/// </summary>
/// <remarks>
/// A request that fails or times out answers null, and the memory is searched by its words alone for that message: an
/// embedding stands beside every turn, so it waits <see cref="EmbeddingOptions.TimeoutSeconds"/> at most.
/// </remarks>
public sealed class LlamaCppTextEmbedder : ITextEmbedder, IDisposable
{
    private const string EmbeddingsPath = "/v1/embeddings";
    private const string UnloadPath = "/models/unload";

    private readonly EmbeddingOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<LlamaCppTextEmbedder> _logger;
    private readonly TimeProvider _clock;

    public LlamaCppTextEmbedder(IOptions<EmbeddingOptions> options, ILogger<LlamaCppTextEmbedder> logger)
        : this(options, logger, new HttpClientHandler(), TimeProvider.System)
    {
    }

    internal LlamaCppTextEmbedder(
        IOptions<EmbeddingOptions> options, ILogger<LlamaCppTextEmbedder> logger, HttpMessageHandler handler, TimeProvider clock)
    {
        _options = options.Value;
        _logger = logger;
        _clock = clock;
        _httpClient = new HttpClient(handler) { BaseAddress = new Uri(_options.Endpoint!), Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    /// <summary>The model's name on the router, which its vectors are kept under.</summary>
    public string? Model => _options.Model;

    public async Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken)
    {
        if (_options.Model is not { Length: > 0 } model)
            return null;
        using var waited = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)), _clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, waited.Token);
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(
                EmbeddingsPath, new LlamaCppEmbeddingRequest { Model = model, Input = Phrase(input) },
                LlmWireJsonContext.Default.LlamaCppEmbeddingRequest, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("The embedding server refused a {Kind}: {Status}", input.Kind, (int)response.StatusCode);
                return null;
            }

            var answer = await response.Content.ReadFromJsonAsync(LlmWireJsonContext.Default.LlamaCppEmbeddingAnswer, timeout.Token);
            return answer?.Data is [{ Embedding: { Length: > 0 } vector }, ..] && Normalised(vector) is { } unit
                ? new TextEmbedding(model, unit)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The embedding server did not embed a {Kind}: {Reason}", input.Kind, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Asks the router to let the model go, which ends the process that holds it on the card; true once it is unloaded or
    /// was not loaded.
    /// </summary>
    public async Task<bool> UnloadAsync(CancellationToken cancellationToken)
    {
        if (_options.Model is not { Length: > 0 } model)
            return true;
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(
                UnloadPath, new LlamaCppModelRequest { Model = model }, LlmWireJsonContext.Default.LlamaCppModelRequest, cancellationToken);
            // The router refuses to unload a model that is not loaded, which is the state asked for.
            if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                return true;
            _logger.LogWarning("The embedding server did not unload {Model}: {Status}", model, (int)response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            // No server is no model on the card.
            _logger.LogInformation("The embedding server is not reachable to unload {Model}: {Reason}", model, ex.Message);
            return true;
        }
    }

    /// <summary>
    /// <paramref name="input"/> as the model reads it: a query or a document in the shape its card gives, the text cut to
    /// <see cref="EmbeddingOptions.MaxInputChars"/> first.
    /// </summary>
    internal string Phrase(EmbeddingInput input)
    {
        var text = input.Text.Length > _options.MaxInputChars ? input.Text[.._options.MaxInputChars] : input.Text;
        return input.Kind == EmbeddingKinds.Query
            ? _options.QueryFormat.Replace("{text}", text, StringComparison.Ordinal)
            : _options.DocumentFormat
                .Replace("{title}", string.IsNullOrWhiteSpace(input.Title) ? "none" : input.Title, StringComparison.Ordinal)
                .Replace("{text}", text, StringComparison.Ordinal);
    }

    private static float[]? Normalised(float[] vector)
    {
        double sum = 0;
        foreach (var v in vector)
            sum += v * v;
        if (sum == 0 || double.IsNaN(sum))
            return null;
        var norm = (float)Math.Sqrt(sum);
        return [.. vector.Select(v => v / norm)];
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>The body of <c>POST /v1/embeddings</c>: one text, for the named model.</summary>
public sealed record LlamaCppEmbeddingRequest
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("input")] public string Input { get; init; } = "";
    [JsonPropertyName("encoding_format")] public string EncodingFormat { get; init; } = "float";
}

/// <summary>What <c>POST /v1/embeddings</c> answers: the vector of each text, in order.</summary>
public sealed record LlamaCppEmbeddingAnswer
{
    [JsonPropertyName("data")] public List<LlamaCppEmbeddingData> Data { get; init; } = [];
}

/// <summary>One text's vector.</summary>
public sealed record LlamaCppEmbeddingData
{
    [JsonPropertyName("embedding")] public float[] Embedding { get; init; } = [];
}

/// <summary>The body of the router's <c>POST /models/unload</c>: the model's name.</summary>
public sealed record LlamaCppModelRequest
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
}
