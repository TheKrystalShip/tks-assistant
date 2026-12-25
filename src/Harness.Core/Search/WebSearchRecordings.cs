using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Search;

/// <summary>
/// Answers <c>web_search</c> for a suite's conversations from recorded results, so a suite run never
/// reaches the provider and never spends the day's budget, and <c>webfetch</c> of a result whose page is recorded with it.
/// </summary>
/// <remarks>
/// A recording is a <c>*.json</c> file in the replay directory holding <c>{ "query": "...", "results":
/// [ { "title", "url", "content" } ] }</c>, the shape of the provider's own answer. The directory is read
/// on every search, so a recording added between runs needs no restart. A query takes the recording whose
/// words overlap it most, provided at least <see cref="MinimumOverlap"/> of the words of the two are
/// shared: the model words the same question a little differently from run to run. A query no recording
/// is near answers a failure naming it, and the log says so.
/// <para>
/// A recording whose file name starts with <see cref="CasePrefix"/> is one case's own: the suite writes it
/// before that case and removes it after, so while it is there it answers every query, however the model
/// words it.
/// </para>
/// <para>
/// A recorded result may also hold <c>page</c>, the HTML served at its address. A fetch of that address reads it as it
/// reads any page (<see cref="PageFetcher.Read"/>), with the network alone left out. An address no recording holds a page
/// for is fetched from the web, as any conversation's is.
/// </para>
/// </remarks>
internal sealed class WebSearchRecordings
{
    /// <summary>The least share of the words of a query and a recording, together, they must have in common.</summary>
    public const double MinimumOverlap = 0.6;

    /// <summary>How a case's own recording's file name starts.</summary>
    public const string CasePrefix = "case-";

    private readonly WebSearchOptions _options;
    private readonly string _directory;
    private readonly ILogger _logger;

    public WebSearchRecordings(WebSearchOptions options, string stateDirectory, ILogger logger)
    {
        _options = options;
        _directory = string.IsNullOrWhiteSpace(options.ReplayDirectory)
            ? Path.Combine(stateDirectory, "web-search-replay")
            : options.ReplayDirectory;
        _logger = logger;
    }

    /// <summary>Whether the conversation is a suite's: its id starts with <see cref="WebSearchOptions.ReplayPrefix"/>.</summary>
    public bool Covers(string conversationId) =>
        !string.IsNullOrEmpty(_options.ReplayPrefix)
        && conversationId.StartsWith(_options.ReplayPrefix, StringComparison.Ordinal);

    public Result<IReadOnlyList<SearchHit>> Answer(string query)
    {
        var wanted = Words(query);
        WebSearchRecording? best = null;
        var bestOverlap = 0.0;

        foreach (var (file, recording) in Read())
        {
            if (recording.Query is not { Length: > 0 } recorded)
                continue;

            var overlap = Path.GetFileName(file).StartsWith(CasePrefix, StringComparison.Ordinal)
                ? 1.0
                : Overlap(wanted, Words(recorded));
            if (overlap > bestOverlap)
            {
                best = recording;
                bestOverlap = overlap;
            }
        }

        if (best is null || bestOverlap < MinimumOverlap)
        {
            _logger.LogWarning(
                "No web search recording answers the query {Query} in {Directory}; the provider is not called for a suite", query, _directory);
            return Result.Failure<IReadOnlyList<SearchHit>>("no recorded result answers this query in a suite run");
        }

        _logger.LogInformation("The query {Query} is answered from the recording of {Recorded}", query, best.Query);
        IReadOnlyList<SearchHit> hits =
        [
            .. (best.Results ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r.Url))
                .Take(_options.MaxResults)
                .Select(r => new SearchHit(r.Title ?? "", r.Url!, r.Content ?? "")),
        ];
        return Result.Success(hits);
    }

    /// <summary>What is recorded as served at <paramref name="url"/>; null when no recording holds a page there.</summary>
    public RecordedPage? Page(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var wanted))
            return null;

        foreach (var (file, recording) in Read())
        {
            foreach (var hit in recording.Results ?? [])
            {
                if (hit.Page is null || !Uri.TryCreate(hit.Url, UriKind.Absolute, out var held) || Address(held) != Address(wanted))
                    continue;
                _logger.LogInformation("The page {Url} is answered from the recording {File}", hit.Url, file);
                return new RecordedPage(held.ToString(), hit.Page);
            }
        }

        return null;
    }

    // A model may write an address with or without its last slash.
    private static string Address(Uri uri) => uri.GetLeftPart(UriPartial.Query).TrimEnd('/');

    private IEnumerable<(string File, WebSearchRecording Recording)> Read()
    {
        if (!Directory.Exists(_directory))
            yield break;

        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            WebSearchRecording? recording;
            try
            {
                recording = JsonSerializer.Deserialize(File.ReadAllText(file), WebSearchJson.Default.WebSearchRecording);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "The web search recording {File} could not be read", file);
                continue;
            }

            if (recording is not null)
                yield return (file, recording);
        }
    }

    private static HashSet<string> Words(string text) =>
    [
        .. text.Split(
                [.. text.Where(c => !char.IsLetterOrDigit(c)).Distinct()],
                StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.ToLowerInvariant()),
    ];

    /// <summary>The share of the words of both that they have in common.</summary>
    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0;

        var shared = a.Count(b.Contains);
        return (double)shared / (a.Count + b.Count - shared);
    }
}

internal sealed record WebSearchRecording(
    [property: JsonPropertyName("query")] string? Query,
    [property: JsonPropertyName("results")] List<RecordedHit>? Results);

/// <summary>What a recording holds as served at an address.</summary>
internal sealed record RecordedPage(string Url, string Html);

/// <summary>A recorded result, as a provider writes one, with the HTML served at its address when a fetch may read it.</summary>
internal sealed record RecordedHit(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("page")] string? Page);
