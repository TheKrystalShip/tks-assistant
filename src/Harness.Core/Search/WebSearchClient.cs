using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Search;

/// <summary>
/// Runs a search through the configured providers in order, or answers a suite's from recordings. Never throws
/// except for cancellation: a spent budget, a transport failure, a non-success status, an unreadable answer and a
/// search past its timeout are each a failure whose message the model can act on.
/// </summary>
/// <remarks>
/// A search goes to the first provider whose day's budget allows it, and moves to the next when that one fails in
/// any of those ways (a SearXNG instance whose engines all refused it included). A provider that answers results, or
/// answers none with no engine refusing, ends the search. When every provider fails, the failure is
/// <see cref="BudgetSpent"/> if every budget was spent, else the first provider's. Which provider answered is the
/// log's, never the model's.
/// </remarks>
internal sealed class WebSearchClient : IDisposable
{
    private readonly WebSearchOptions _options;
    private readonly WebSearchBudget _budget;
    private readonly ILogger<WebSearchClient> _logger;
    private readonly HttpMessageHandler _handler;
    private readonly List<ISearchProvider> _providers;
    private readonly WebSearchRecordings _recordings;
    private readonly Lock _gate = new();
    private readonly List<(string Key, IReadOnlyList<SearchHit> Hits)> _kept = [];

    public WebSearchClient(IOptions<WebSearchOptions> options, WebSearchBudget budget, ILogger<WebSearchClient> logger)
        : this(options, budget, logger, new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
    }

    /// <param name="handler">The transport every provider shares; a test answers for the providers by passing its own.</param>
    internal WebSearchClient(
        IOptions<WebSearchOptions> options, WebSearchBudget budget, ILogger<WebSearchClient> logger, HttpMessageHandler handler)
    {
        _options = options.Value;
        _budget = budget;
        _logger = logger;
        _handler = handler;
        _recordings = new WebSearchRecordings(_options, budget.StateDirectory, logger);

        var seen = new Dictionary<SearchProviderKind, int>();
        _providers = [];
        foreach (var entry in _options.Providers.Where(p => p.Usable))
        {
            var n = seen[entry.Kind] = seen.GetValueOrDefault(entry.Kind) + 1;
            var name = entry.Kind.ToString().ToLowerInvariant() + (n > 1 ? $"-{n}" : "");
            _providers.Add(SearchProvider.Create(name, entry, handler, logger));
        }
    }

    /// <summary>Whether the tool is on offer: at least one provider is usable.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>The most characters of a snippet the model is given.</summary>
    public int SnippetChars => _options.SnippetChars;

    /// <summary>How many results the model is given at a time.</summary>
    public int PageSize => Math.Max(1, _options.PageSize);

    /// <summary>How many searches are kept for their later pages, the newest first.</summary>
    public const int KeptSearches = 64;

    /// <summary>The failure that says every provider's budget for the day is spent, as opposed to a fault of the search.</summary>
    public const string BudgetSpent = "the daily search limit is spent";

    /// <summary>
    /// The results of <paramref name="query"/> in <paramref name="conversationId"/>: those of the same search kept from
    /// earlier in the conversation, so a later page spends no search, or a new search's.
    /// </summary>
    /// <param name="conversationId">The conversation the search is for; a suite's is answered from recordings.</param>
    public async Task<Result<IReadOnlyList<SearchHit>>> SearchAsync(
        string query, string conversationId, CancellationToken cancellationToken)
    {
        var key = conversationId + "\n" + string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        lock (_gate)
        {
            if (_kept.FirstOrDefault(k => k.Key == key) is { Hits: not null } kept)
                return Result.Success(kept.Hits);
        }

        var searched = await FetchAsync(query, conversationId, cancellationToken);
        if (searched.IsSuccess)
        {
            lock (_gate)
            {
                _kept.RemoveAll(k => k.Key == key);
                _kept.Insert(0, (key, searched.Value!));
                if (_kept.Count > KeptSearches)
                    _kept.RemoveRange(KeptSearches, _kept.Count - KeptSearches);
            }
        }

        return searched;
    }

    /// <summary>
    /// The page a suite's recording holds at <paramref name="url"/>; null in any other conversation, and where no recording
    /// holds one.
    /// </summary>
    public RecordedPage? RecordedPage(string url, string conversationId) =>
        _recordings.Covers(conversationId) ? _recordings.Page(url) : null;

    private async Task<Result<IReadOnlyList<SearchHit>>> FetchAsync(
        string query, string conversationId, CancellationToken cancellationToken)
    {
        if (_recordings.Covers(conversationId))
            return _recordings.Answer(query);

        if (_providers.Count == 0)
            return Fail("web search is not configured on this harness");

        string? firstFailure = null;
        foreach (var provider in _providers)
        {
            if (!_budget.TryConsume(provider.Name, provider.Options.MaxCallsPerDay))
            {
                _logger.LogInformation("The search provider {Provider} has spent its searches for today", provider.Name);
                continue;
            }

            var searched = await AskAsync(provider, query, cancellationToken);
            if (searched.IsSuccess)
            {
                _logger.LogDebug("The search provider {Provider} answered {Count} results", provider.Name, searched.Value!.Count);
                return searched;
            }

            firstFailure ??= searched.Error;
        }

        return Fail(firstFailure ?? BudgetSpent);
    }

    private async Task<Result<IReadOnlyList<SearchHit>>> AskAsync(
        ISearchProvider provider, string query, CancellationToken cancellationToken)
    {
        var timeout = provider.Options.EffectiveTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        try
        {
            var searched = await provider.SearchAsync(query, _options.MaxResults, deadline.Token);
            if (searched.IsFailure)
                _logger.LogWarning("The search provider {Provider} failed: {Error}", provider.Name, searched.Error);
            return searched;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("The search provider {Provider} did not answer within {Seconds} seconds", provider.Name, timeout.TotalSeconds);
            return Fail($"the search did not answer within {timeout.TotalSeconds:0.#} seconds");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogWarning(ex, "The search provider {Provider} could not complete the search", provider.Name);
            return Fail("the search could not be completed");
        }
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        _handler.Dispose();
    }

    private static Result<IReadOnlyList<SearchHit>> Fail(string error) =>
        Result.Failure<IReadOnlyList<SearchHit>>(error);
}
