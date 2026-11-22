using System.Globalization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Search;

/// <summary>
/// The harness-wide ceiling on searches per UTC day. Every plugin is offered the tool, so this is the
/// one guard in front of the provider's quota.
/// </summary>
/// <remarks>
/// The count is kept in a small file (<c>yyyy-MM-dd count</c>) rewritten on each search, so a restart
/// does not hand back a spent day. A file that cannot be read or written leaves the count in memory
/// alone and says so in the log.
/// </remarks>
internal sealed class WebSearchBudget
{
    private readonly WebSearchOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<WebSearchBudget> _logger;
    private readonly string _path;
    private readonly Lock _gate = new();
    private DateOnly _day;
    private int _count;

    public WebSearchBudget(
        IOptions<WebSearchOptions> options,
        IOptions<ConversationOptions> conversation,
        TimeProvider clock,
        ILogger<WebSearchBudget> logger)
    {
        _options = options.Value;
        _clock = clock;
        _logger = logger;

        var database = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;
        _path = string.IsNullOrWhiteSpace(_options.StatePath)
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database))!, "web-search-calls")
            : _options.StatePath;

        _day = Today();
        Load();
    }

    /// <summary>The directory the count is kept in: the harness's state directory.</summary>
    public string StateDirectory => Path.GetDirectoryName(_path)!;

    /// <summary>Reserves one search against today's budget; false, reserving nothing, once it is spent.</summary>
    public bool TryConsume()
    {
        lock (_gate)
        {
            var today = Today();
            if (today != _day)
            {
                _day = today;
                _count = 0;
            }

            if (_count >= _options.MaxCallsPerDay)
                return false;

            _count++;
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

            var parts = File.ReadAllText(_path).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2
                && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && day == _day)
                _count = count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The web search call count at {Path} could not be read; counting from zero", _path);
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, string.Create(CultureInfo.InvariantCulture, $"{_day:yyyy-MM-dd} {_count}\n"));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The web search call count could not be written to {Path}", _path);
        }
    }
}
