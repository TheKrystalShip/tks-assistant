using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Search;

/// <summary>One result of a search.</summary>
internal sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>
/// One provider behind <c>web_search</c>. A search answers the hits, or a failure whose message the model can act on
/// for an answer that came back wrong. A transport failure or an unreadable answer is thrown as
/// <see cref="HttpRequestException"/> or <see cref="JsonException"/>, and <see cref="WebSearchClient"/> turns it, and
/// a search past the provider's timeout, into a failure.
/// </summary>
internal interface ISearchProvider : IDisposable
{
    /// <summary>The provider's name in the log and in the budget's counts.</summary>
    string Name { get; }

    /// <summary>The provider's entry of <c>WebSearch:Providers</c>.</summary>
    SearchProviderOptions Options { get; }

    Task<Result<IReadOnlyList<SearchHit>>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken);
}

internal static class SearchProvider
{
    /// <summary>The provider an entry describes, over <paramref name="handler"/>.</summary>
    public static ISearchProvider Create(
        string name, SearchProviderOptions options, HttpMessageHandler handler, ILogger logger) => options.Kind switch
    {
        SearchProviderKind.Searxng => new SearxngProvider(name, options, Http(options, handler, options.Token), logger),
        _ => new TavilyProvider(name, options, Http(options, handler, options.ApiKey)),
    };

    private static HttpClient Http(SearchProviderOptions options, HttpMessageHandler handler, string? bearer)
    {
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(options.EffectiveEndpoint!, UriKind.Absolute),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        if (!string.IsNullOrWhiteSpace(bearer))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return http;
    }

    public static Result<IReadOnlyList<SearchHit>> Hits(IEnumerable<SearchResponseHit>? results, int maxResults) =>
        Result.Success<IReadOnlyList<SearchHit>>(
        [
            .. (results ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r.Url))
                .Take(maxResults)
                .Select(r => new SearchHit(r.Title ?? "", r.Url!, r.Content ?? "")),
        ]);

    public static Result<IReadOnlyList<SearchHit>> Answered(HttpStatusCode status) =>
        Result.Failure<IReadOnlyList<SearchHit>>($"the search provider answered {(int)status}");
}

/// <summary>
/// Tavily's search API: <c>POST search</c> with the key as a bearer header. Requests ask for
/// <c>include_answer=false</c>: the model does the synthesis, so the provider's own answer would be spend for nothing.
/// </summary>
internal sealed class TavilyProvider(string name, SearchProviderOptions options, HttpClient http)
    : ISearchProvider
{
    public string Name => name;

    public SearchProviderOptions Options => options;

    public async Task<Result<IReadOnlyList<SearchHit>>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(
            new SearchRequest(query, options.SearchDepth, maxResults, IncludeAnswer: false),
            WebSearchJson.Default.SearchRequest);

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("search", content, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return SearchProvider.Answered(response.StatusCode);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var parsed = JsonSerializer.Deserialize(json, WebSearchJson.Default.SearchResponse);
        return SearchProvider.Hits(parsed?.Results, maxResults);
    }

    public void Dispose() => http.Dispose();
}

/// <summary>
/// A SearXNG instance's search API: <c>GET search?q=…&amp;format=json</c>, with <c>language</c> when the entry names
/// one and the entry's token as a bearer header when it holds one. An instance that answers no results while
/// naming engines that did not answer has been refused by its engines, which is a failure, not "nothing found".
/// </summary>
internal sealed class SearxngProvider(string name, SearchProviderOptions options, HttpClient http, ILogger logger)
    : ISearchProvider
{
    public string Name => name;

    public SearchProviderOptions Options => options;

    public async Task<Result<IReadOnlyList<SearchHit>>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken)
    {
        var address = "search?format=json&q=" + Uri.EscapeDataString(query);
        if (!string.IsNullOrWhiteSpace(options.Language))
            address += "&language=" + Uri.EscapeDataString(options.Language);

        using var response = await http.GetAsync(address, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
                logger.LogWarning("The SearXNG instance {Provider} does not serve JSON (search.formats), or refuses the token", name);
            else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                logger.LogWarning("The SearXNG instance {Provider} limits the harness: its limiter is on", name);

            return SearchProvider.Answered(response.StatusCode);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var parsed = JsonSerializer.Deserialize(json, WebSearchJson.Default.SearxngResponse);
        var silent = (parsed?.UnresponsiveEngines ?? [])
            .Where(e => e is { Count: > 0 } && !string.IsNullOrEmpty(e[0]))
            .Select(e => e.Count > 1 && !string.IsNullOrEmpty(e[1]) ? $"{e[0]} ({e[1]})" : e[0]!)
            .ToList();
        if (silent.Count > 0)
            logger.LogInformation("Engines of the SearXNG instance {Provider} did not answer: {Engines}", name, string.Join(", ", silent));

        var hits = SearchProvider.Hits(parsed?.Results, maxResults);
        return hits.Value!.Count == 0 && silent.Count > 0
            ? Result.Failure<IReadOnlyList<SearchHit>>("the search engines behind the provider did not answer")
            : hits;
    }

    public void Dispose() => http.Dispose();
}

internal sealed record SearchRequest(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("search_depth")] string SearchDepth,
    [property: JsonPropertyName("max_results")] int MaxResults,
    [property: JsonPropertyName("include_answer")] bool IncludeAnswer);

internal sealed record SearchResponse(
    [property: JsonPropertyName("results")] List<SearchResponseHit>? Results);

/// <summary>A result as Tavily, SearXNG and the recordings all write it.</summary>
internal sealed record SearchResponseHit(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("content")] string? Content);

/// <summary>A SearXNG answer: its results, and the engines that did not answer as <c>[name, reason]</c> pairs.</summary>
internal sealed record SearxngResponse(
    [property: JsonPropertyName("results")] List<SearchResponseHit>? Results,
    [property: JsonPropertyName("unresponsive_engines")] List<List<string?>>? UnresponsiveEngines);

[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(SearchResponse))]
[JsonSerializable(typeof(SearxngResponse))]
[JsonSerializable(typeof(WebSearchRecording))]
internal sealed partial class WebSearchJson : JsonSerializerContext;
