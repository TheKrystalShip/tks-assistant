using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Search;

/// <summary>One result of a search.</summary>
internal sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>
/// Runs a search against the provider (Tavily), or answers a suite's from recordings. Never throws except for cancellation: a spent budget, a
/// transport failure, a non-success status and an unreadable answer are each a failure whose message the
/// model can act on.
/// </summary>
/// <remarks>
/// Requests ask for <c>include_answer=false</c>: the model does the synthesis, so the provider's own
/// answer would be spend for nothing. The key travels as a bearer header.
/// </remarks>
internal sealed class WebSearchClient : IDisposable
{
    private readonly WebSearchOptions _options;
    private readonly WebSearchBudget _budget;
    private readonly ILogger<WebSearchClient> _logger;
    private readonly HttpClient _http;
    private readonly WebSearchRecordings _recordings;

    public WebSearchClient(IOptions<WebSearchOptions> options, WebSearchBudget budget, ILogger<WebSearchClient> logger)
        : this(options, budget, logger, new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
    }

    /// <param name="handler">The transport; a test answers for the provider by passing its own.</param>
    internal WebSearchClient(
        IOptions<WebSearchOptions> options, WebSearchBudget budget, ILogger<WebSearchClient> logger, HttpMessageHandler handler)
    {
        _options = options.Value;
        _budget = budget;
        _logger = logger;
        _recordings = new WebSearchRecordings(_options, budget.StateDirectory, logger);
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(_options.Endpoint, UriKind.Absolute),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    /// <summary>Whether the tool is on offer: a key is held and the daily budget allows a search.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>The most characters of a snippet the model is given.</summary>
    public int SnippetChars => _options.SnippetChars;

    /// <summary>The failure that says the day's budget is spent, as opposed to a fault of the search.</summary>
    public const string BudgetSpent = "the daily search limit is spent";

    /// <param name="conversationId">The conversation the search is for; a suite's is answered from recordings.</param>
    public async Task<Result<IReadOnlyList<SearchHit>>> SearchAsync(
        string query, string conversationId, CancellationToken cancellationToken)
    {
        if (_recordings.Covers(conversationId))
            return _recordings.Answer(query);

        if (!_options.Enabled)
            return Fail("web search is not configured on this harness");

        if (!_budget.TryConsume())
            return Fail(BudgetSpent);

        var body = JsonSerializer.Serialize(
            new SearchRequest(query, _options.SearchDepth, _options.MaxResults, IncludeAnswer: false),
            WebSearchJson.Default.SearchRequest);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.Timeout);

        try
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("search", content, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("The search provider answered {Status}", (int)response.StatusCode);
                return Fail($"the search provider answered {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            var parsed = JsonSerializer.Deserialize(json, WebSearchJson.Default.SearchResponse);
            IReadOnlyList<SearchHit> hits =
            [
                .. (parsed?.Results ?? [])
                    .Where(r => !string.IsNullOrWhiteSpace(r.Url))
                    .Take(_options.MaxResults)
                    .Select(r => new SearchHit(r.Title ?? "", r.Url!, r.Content ?? "")),
            ];
            return Result.Success(hits);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail($"the search did not answer within {(int)_options.Timeout.TotalSeconds} seconds");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogWarning(ex, "The web search failed");
            return Fail("the search could not be completed");
        }
    }

    public void Dispose() => _http.Dispose();

    private static Result<IReadOnlyList<SearchHit>> Fail(string error) =>
        Result.Failure<IReadOnlyList<SearchHit>>(error);
}

internal sealed record SearchRequest(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("search_depth")] string SearchDepth,
    [property: JsonPropertyName("max_results")] int MaxResults,
    [property: JsonPropertyName("include_answer")] bool IncludeAnswer);

internal sealed record SearchResponse(
    [property: JsonPropertyName("results")] List<SearchResponseHit>? Results);

internal sealed record SearchResponseHit(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("content")] string? Content);

[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(SearchResponse))]
[JsonSerializable(typeof(WebSearchRecording))]
internal sealed partial class WebSearchJson : JsonSerializerContext;
