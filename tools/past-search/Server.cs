using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>The llama-server a run asks, at the address and with the key <c>model.sh</c> or <c>elsewhere.sh</c> gives in the environment.</summary>
internal sealed class Server : IDisposable
{
    private readonly HttpClient _http;
    private Dictionary<string, double>? _barred;

    private Server(HttpClient http) => _http = http;

    /// <summary>The seed every request of the run is asked with, PAST_SEARCH_SEED, for a run that is made several times; null when none is given.</summary>
    public static int? Seed { get; } = int.TryParse(Environment.GetEnvironmentVariable("PAST_SEARCH_SEED"), out var seed) ? seed : null;

    /// <summary>The server the environment names; null when it names none.</summary>
    public static Server? FromEnvironment()
    {
        if (Environment.GetEnvironmentVariable("Llm__Endpoint") is not { Length: > 0 } address)
            return null;
        var http = new HttpClient { BaseAddress = new Uri(address.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(5) };
        if (Environment.GetEnvironmentVariable("TKS_SUITE_MODEL_KEY_FILE") is { Length: > 0 } file)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(file).Trim());
        return new Server(http);
    }

    /// <summary>
    /// The embedder of single queries: a host's query router (tks-embedding's <c>tks-embedding-query</c>), for a run whose card holds
    /// another model. Null when PAST_SEARCH_QUERY_KEY_FILE names no key.
    /// </summary>
    public static Server? ForQueries()
    {
        if (Environment.GetEnvironmentVariable("PAST_SEARCH_QUERY_KEY_FILE") is not { Length: > 0 } file)
            return null;
        var address = Environment.GetEnvironmentVariable("PAST_SEARCH_QUERY_ENDPOINT") ?? "http://127.0.0.1:8085";
        var http = new HttpClient { BaseAddress = new Uri(address.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(file).Trim());
        return new Server(http);
    }

    public static Server Required() => FromEnvironment() ?? throw new InvalidOperationException(
        "No model server: run this through model.sh, or through tools/suite/elsewhere.sh for the 12B (README.md).");

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts) =>
        [.. (await PostAsync("v1/embeddings", new EmbeddingRequest(texts, "embeddinggemma-2-q8_0"), Json.Default.EmbeddingRequest, Json.Default.EmbeddingAnswer))
            .Data.OrderBy(d => d.Index).Select(d => d.Embedding)];

    public Task<RerankAnswer> RerankAsync(string query, IReadOnlyList<string> documents) =>
        PostAsync("v1/rerank", new RerankRequest(query, documents), Json.Default.RerankRequest, Json.Default.RerankAnswer);

    /// <summary>
    /// Asks the chat model with its reasoning off, as the harness does: the token that opens a reasoning channel is barred
    /// after a person's message, or Gemma may open one after another until its cap (<c>ModelFamilies.Gemma4</c>).
    /// </summary>
    public async Task<(ChatAnswer Answer, double Seconds)> ChatAsync(ChatRequest request)
    {
        if (_barred is null)
        {
            var ids = await PostAsync("tokenize", new TokenizeRequest("<|channel>", true), Json.Default.TokenizeRequest, Json.Default.TokenizeAnswer);
            _barred = ids.Tokens is [var id] ? new Dictionary<string, double> { [$"{id}"] = -100 } : [];
        }

        if (request.Messages[^1].Role == "user" && _barred.Count > 0)
            request = request with { LogitBias = _barred };
        var watch = Stopwatch.StartNew();
        var answer = await PostAsync("v1/chat/completions", request, Json.Default.ChatRequest, Json.Default.ChatAnswer);
        return (answer, watch.Elapsed.TotalSeconds);
    }

    private async Task<TOut> PostAsync<TIn, TOut>(string path, TIn body, JsonTypeInfo<TIn> writes, JsonTypeInfo<TOut> reads)
    {
        using var answer = await _http.PostAsJsonAsync(path, body, writes);
        if (!answer.IsSuccessStatusCode)
            throw new HttpRequestException($"{path}: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync()}");
        return await answer.Content.ReadFromJsonAsync(reads) ?? throw new InvalidDataException($"{path} answered nothing.");
    }

    public void Dispose() => _http.Dispose();
}
