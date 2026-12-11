namespace TheKrystalShip.Harness.Search;

/// <summary>The <c>web_search</c> base tool's configuration. Bound from <c>WebSearch</c>.</summary>
public sealed class WebSearchOptions
{
    public const string Section = "WebSearch";

    /// <summary>
    /// The search providers, in the order they are asked: a search goes to the first usable one, and moves to the
    /// next when it fails (<see cref="WebSearchClient"/>). With none usable, the tool is not offered to any plugin.
    /// </summary>
    public List<SearchProviderOptions> Providers { get; set; } = [];

    /// <summary>
    /// The most results one search asks a provider for. They are kept for the conversation and given to the model
    /// a page at a time (<see cref="PageSize"/>): a later page is read from what was kept, with no new search.
    /// </summary>
    public int MaxResults { get; set; } = 10;

    /// <summary>How many results the model is given at a time.</summary>
    public int PageSize { get; set; } = 3;

    /// <summary>The most characters of each result's snippet the model is given.</summary>
    public int SnippetChars { get; set; } = 300;

    /// <summary>
    /// The file the day's call counts are kept in, one line per provider. Blank means <c>web-search-calls</c> beside
    /// the conversation database, in the harness's state directory.
    /// </summary>
    public string? StatePath { get; set; }

    /// <summary>
    /// A conversation whose id starts with this is a suite's: its searches are answered from recordings and
    /// never reach a provider or a budget. The behavioural suites name their conversations
    /// <c>suite-...</c>; blank switches the replay off. A plugin that lets a person name a conversation
    /// gives them nothing by it but searches from recordings.
    /// </summary>
    public string ReplayPrefix { get; set; } = "suite-";

    /// <summary>
    /// The directory of recordings a suite's searches are answered from. Blank means <c>web-search-replay</c>
    /// beside the conversation database.
    /// </summary>
    public string? ReplayDirectory { get; set; }

    /// <summary>Whether the tool is offered: at least one provider is usable.</summary>
    public bool Enabled => Providers.Any(p => p.Usable);
}

/// <summary>The kinds of search provider the harness speaks to.</summary>
public enum SearchProviderKind
{
    /// <summary>Tavily's search API, by key.</summary>
    Tavily,

    /// <summary>A SearXNG instance's JSON search API, by address.</summary>
    Searxng,
}

/// <summary>One search provider: an entry of <c>WebSearch:Providers</c>.</summary>
public sealed class SearchProviderOptions
{
    /// <summary>The Tavily API's address, the endpoint of a Tavily entry that names none.</summary>
    public const string TavilyEndpoint = "https://api.tavily.com/";

    /// <summary>Which provider this is.</summary>
    public SearchProviderKind Kind { get; set; }

    /// <summary>
    /// The provider's address. A SearXNG entry needs one, which may carry a path (<c>https://host/searx/</c>); a
    /// Tavily entry defaults to <see cref="TavilyEndpoint"/>.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// Tavily's key, sent as a bearer header. Supplied by the environment
    /// (<c>WebSearch__Providers__N__ApiKey</c>), never kept in a file beside the binary.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// A SearXNG instance's token, sent as a bearer header on every request when set: the credential a published
    /// instance's reverse proxy checks. Supplied by the environment like <see cref="ApiKey"/>.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>
    /// The language a SearXNG search asks for. <c>auto</c> has the instance take it from the query; blank leaves it
    /// to the instance's own default.
    /// </summary>
    public string? Language { get; set; } = "auto";

    /// <summary>Tavily's search depth: <c>basic</c> costs one credit a search, <c>advanced</c> two.</summary>
    public string SearchDepth { get; set; } = "basic";

    /// <summary>
    /// The most searches this provider runs in a UTC day. Zero or less takes it out of the order. The count
    /// survives a restart.
    /// </summary>
    public int MaxCallsPerDay { get; set; } = 200;

    /// <summary>
    /// How long one search may take before the next provider is asked. Blank means 10 seconds for Tavily and 4 for
    /// SearXNG, which waits on its own engines for a few seconds at most.
    /// </summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>The timeout in force: <see cref="Timeout"/>, else the kind's own.</summary>
    public TimeSpan EffectiveTimeout => Timeout ?? (Kind == SearchProviderKind.Searxng
        ? TimeSpan.FromSeconds(4)
        : TimeSpan.FromSeconds(10));

    /// <summary>The address in force: <see cref="Endpoint"/>, else Tavily's for a Tavily entry.</summary>
    public string? EffectiveEndpoint => string.IsNullOrWhiteSpace(Endpoint)
        ? Kind == SearchProviderKind.Tavily ? TavilyEndpoint : null
        : Endpoint.EndsWith('/') ? Endpoint : Endpoint + "/";

    /// <summary>Whether the entry can search: it has what its kind needs and a budget above zero.</summary>
    public bool Usable => MaxCallsPerDay > 0 && Kind switch
    {
        SearchProviderKind.Tavily => !string.IsNullOrWhiteSpace(ApiKey),
        SearchProviderKind.Searxng => Uri.TryCreate(EffectiveEndpoint, UriKind.Absolute, out _),
        _ => false,
    };
}
