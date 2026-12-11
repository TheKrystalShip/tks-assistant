using System.Globalization;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Search;

/// <summary>
/// The harness-wide ceilings on searches per UTC day, one per provider. Every plugin is offered the tool, so this is
/// the one guard in front of each provider: Tavily's paid credits, and how often one address calls the engines
/// behind a SearXNG instance.
/// </summary>
/// <remarks>
/// The counts are kept in a small file, one <c>provider yyyy-MM-dd count</c> line each, rewritten on each search,
/// so a restart does not hand back a spent day. A file that cannot be read or written leaves the counts in memory
/// alone and says so in the log; a line of an earlier day, or one that cannot be read, counts for nothing.
/// </remarks>
internal sealed class WebSearchBudget
{
    private readonly TimeProvider _clock;
    private readonly ILogger<WebSearchBudget> _logger;
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private DateOnly _day;

    public WebSearchBudget(
        IOptions<WebSearchOptions> options,
        IOptions<ConversationOptions> conversation,
        TimeProvider clock,
        ILogger<WebSearchBudget> logger)
    {
        _clock = clock;
        _logger = logger;

        var database = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;
        _path = string.IsNullOrWhiteSpace(options.Value.StatePath)
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database))!, "web-search-calls")
            : options.Value.StatePath;

        _day = Today();
        Load();
    }

    /// <summary>The directory the counts are kept in: the harness's state directory.</summary>
    public string StateDirectory => Path.GetDirectoryName(_path)!;

    /// <summary>
    /// Reserves one search of <paramref name="provider"/> against its <paramref name="limit"/> for today; false,
    /// reserving nothing, once that is spent.
    /// </summary>
    public bool TryConsume(string provider, int limit)
    {
        lock (_gate)
        {
            var today = Today();
            if (today != _day)
            {
                _day = today;
                _counts.Clear();
            }

            var count = _counts.GetValueOrDefault(provider);
            if (count >= limit)
                return false;

            _counts[provider] = count + 1;
            Save();
            return true;
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;

            foreach (var line in File.ReadAllLines(_path))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3
                    && DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    && day == _day)
                    _counts[parts[0]] = count;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The web search call counts at {Path} could not be read; counting from zero", _path);
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var text = new StringBuilder();
            foreach (var (provider, count) in _counts.OrderBy(c => c.Key, StringComparer.Ordinal))
                text.Append(CultureInfo.InvariantCulture, $"{provider} {_day:yyyy-MM-dd} {count}\n");

            var temp = _path + ".tmp";
            File.WriteAllText(temp, text.ToString());
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The web search call counts could not be written to {Path}", _path);
        }
    }
}
