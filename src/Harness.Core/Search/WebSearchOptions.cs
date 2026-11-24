namespace TheKrystalShip.Harness.Search;

/// <summary>The <c>web_search</c> base tool's configuration. Bound from <c>WebSearch</c>.</summary>
public sealed class WebSearchOptions
{
    public const string Section = "WebSearch";

    /// <summary>
    /// The search provider's key (a Tavily key). Supplied by the environment as <c>WebSearch__ApiKey</c>,
    /// never kept in a file beside the binary. With none, the tool is not offered to any plugin.
    /// </summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// The most searches the harness runs in a UTC day, across every plugin. Zero or less switches the
    /// tool off. The count survives a restart.
    /// </summary>
    public int MaxCallsPerDay { get; set; } = 200;

    /// <summary>
    /// The most results one search asks the provider for. They are kept for the conversation and given to the model
    /// a page at a time (<see cref="PageSize"/>): a later page is read from what was kept, with no new search.
    /// </summary>
    public int MaxResults { get; set; } = 10;

    /// <summary>How many results the model is given at a time.</summary>
    public int PageSize { get; set; } = 3;

    /// <summary>The most characters of each result's snippet the model is given.</summary>
    public int SnippetChars { get; set; } = 300;

    /// <summary><c>basic</c> costs one provider credit a search, <c>advanced</c> two.</summary>
    public string SearchDepth { get; set; } = "basic";

    /// <summary>How long one search may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The provider's address.</summary>
    public string Endpoint { get; set; } = "https://api.tavily.com/";

    /// <summary>
    /// The file the day's call count is kept in. Blank means <c>web-search-calls</c> beside the
    /// conversation database, in the harness's state directory.
    /// </summary>
    public string? StatePath { get; set; }

    /// <summary>
    /// A conversation whose id starts with this is a suite's: its searches are answered from recordings and
    /// never reach the provider or the budget. The behavioural suites name their conversations
    /// <c>suite-...</c>; blank switches the replay off. A plugin that lets a person name a conversation
    /// gives them nothing by it but searches from recordings.
    /// </summary>
    public string ReplayPrefix { get; set; } = "suite-";

    /// <summary>
    /// The directory of recordings a suite's searches are answered from. Blank means <c>web-search-replay</c>
    /// beside the conversation database.
    /// </summary>
    public string? ReplayDirectory { get; set; }

    /// <summary>Whether the tool is offered: a key is held and the budget allows a search at all.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(ApiKey) && MaxCallsPerDay > 0;
}
