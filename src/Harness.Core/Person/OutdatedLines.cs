using System.Globalization;
using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What a newly saved line makes untrue: the model is asked in the background which of the saved lines nearest to it no longer hold ("Lives in
/// Girona" once "Has moved to Figueres" is saved), and each of those gets the day before as its last (<see cref="MemoryRecord.Until"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is erased.</b> An ended line leaves the block every turn reads; <c>recall</c> still finds it and says that it has expired, and
/// the person can take its last day away. A verdict that is wrong costs a line its place, never its words.
/// </para>
/// <para>
/// <b>The question is a request of its own</b>, in a slot nobody talks in, and it waits for one (<see cref="IBackendScheduler.ChatAsideAsync"/>),
/// so no conversation is slowed by it. What waits is written down by its key (<c>memory_changes</c>, in the conversation store's file), and a
/// harness that was stopped goes on with it at its start.
/// </para>
/// <para>
/// <b>Only a line that is one line can end</b>: an entry with a text, a file or a last day of its own, a page and a private entry are the
/// person's papers, and one sentence about them does not settle what they hold.
/// </para>
/// </remarks>
internal sealed partial class OutdatedLines : IDisposable
{
    /// <summary>The most saved lines a new one is held against.</summary>
    internal const int Nearest = 8;

    /// <summary>What the reasoning and the answer may run to. One that runs longer names no line.</summary>
    private const int Tokens = 4_096;

    /// <summary>The longest one answer is waited for.</summary>
    private static readonly TimeSpan Within = TimeSpan.FromMinutes(5);

    /// <summary>How long after a request that found no slot the next is made.</summary>
    internal static readonly TimeSpan Again = TimeSpan.FromMinutes(1);

    /// <summary>How long a slot is waited for before the question is given up.</summary>
    private static readonly TimeSpan GiveUp = TimeSpan.FromDays(7);

    private readonly IMemoryStore _memories;
    private readonly MemorySearch _search;
    private readonly IBackendScheduler _scheduler;
    private readonly HarnessOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<OutdatedLines> _logger;
    private readonly string _connectionString;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopped;
    private Task _worker = Task.CompletedTask;
    private bool _running;

    public OutdatedLines(
        IMemoryStore memories, MemorySearch search, IBackendScheduler scheduler, IOptions<HarnessOptions> options, HarnessState state, TimeProvider clock,
        ILogger<OutdatedLines> logger)
    {
        (_memories, _search, _scheduler, _options, _clock, _logger) = (memories, search, scheduler, options.Value, clock, logger);
        _stopped = _shutdown.Token;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = state.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();
        if (!_options.MemoryChanges)
            return;

        Directory.CreateDirectory(state.Directory);
        Run(
            """
            CREATE TABLE IF NOT EXISTS memory_changes (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                person      TEXT    NOT NULL,
                plugin      TEXT    NOT NULL,
                memory_key  TEXT    NOT NULL,
                zone        TEXT    NOT NULL,
                saved_at    INTEGER NOT NULL,
                tries       INTEGER NOT NULL DEFAULT 0
            );
            """);
        // What the last run of the harness left waiting.
        Work();
    }

    /// <summary>One saved line that waits to be held against the others.</summary>
    private sealed record Waiting(long Id, string Subject, string Plugin, string Key, TimeZoneInfo Zone, DateTimeOffset SavedAt);

    /// <summary>Has the line <paramref name="key"/>, which was just saved, held against the others; its days are those of <paramref name="zone"/>.</summary>
    public void Saved(string subject, string plugin, string key, TimeZoneInfo zone)
    {
        if (!_options.MemoryChanges)
            return;
        try
        {
            Run("INSERT INTO memory_changes (person, plugin, memory_key, zone, saved_at) VALUES ($person, $plugin, $key, $zone, $at);",
                ("$person", subject), ("$plugin", plugin), ("$key", key), ("$zone", zone.Id), ("$at", _clock.GetUtcNow().ToUnixTimeSeconds()));
        }
        catch (SqliteException ex)
        {
            // The line itself is saved, and the person is not told otherwise.
            _logger.LogWarning(ex, "A saved line of {Agent} is not held against the others", plugin);
            return;
        }

        Work();
    }

    /// <summary>Completes when no line waits.</summary>
    public Task IdleAsync()
    {
        lock (_gate)
            return _worker;
    }

    // One worker takes the lines one at a time: the second of two saved together is held against what the first one left.
    private void Work()
    {
        lock (_gate)
        {
            if (_running)
                return;
            _running = true;
            _worker = Task.Run(WorkAsync);
        }
    }

    private async Task WorkAsync()
    {
        try
        {
            while (true)
            {
                var done = false;
                try
                {
                    Waiting? next;
                    lock (_gate)
                    {
                        next = Next();
                        if (next is null)
                        {
                            _running = false;
                            return;
                        }
                    }

                    done = _clock.GetUtcNow() - next.SavedAt > GiveUp || await AskAsync(next);
                    // One that found no slot, or whose answer came too late, lets the others go first.
                    Run(done ? "DELETE FROM memory_changes WHERE id = $id;" : "UPDATE memory_changes SET tries = tries + 1 WHERE id = $id;", ("$id", next.Id));
                }
                catch (Exception ex) when (!_stopped.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Which saved lines a new one makes untrue could not be told yet");
                }

                if (!done)
                    await Task.Delay(Again, _clock, _stopped);
            }
        }
        catch (Exception) when (_stopped.IsCancellationRequested)
        {
            // What waits is written down.
        }
    }

    // Whether the line is done with: false when no slot was free for its question.
    private async Task<bool> AskAsync(Waiting line)
    {
        // Read as they are now: the person may have changed or removed a line since.
        if (await _memories.GetAsync(line.Subject, line.Plugin, line.Key, _stopped) is not { } saved)
            return true;
        var near = await NearAsync(line.Subject, line.Plugin, saved, line.Zone, _stopped);
        if (near.Count == 0)
            return true;

        var answer = await _scheduler.ChatAsideAsync(
            null, [LlmMessage.User(Question(saved.Summary, near))], new LlmRequestOptions { Think = true, MaxTokens = Tokens },
            _options.PastConversations.SlotQuiet, Within, _stopped);
        if (answer is null)
            return false;
        await EndAsync(line.Subject, line.Plugin, saved, near, Read(answer.Content, near.Count), line.Zone, _stopped);
        return true;
    }

    private Waiting? Next()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, person, plugin, memory_key, zone, saved_at FROM memory_changes ORDER BY tries, id LIMIT 1;";
        using var row = cmd.ExecuteReader();
        return row.Read()
            ? new Waiting(
                row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3),
                TimeZoneInfo.TryFindSystemTimeZoneById(row.GetString(4), out var zone) ? zone : TimeZoneInfo.Utc,
                DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(5)))
            : null;
    }

    private void Run(string sql, params ReadOnlySpan<(string Name, object Value)> values)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // The lines the search finds nearest, then the newest of the rest: a line in quite other words may be about the same thing.
    private async Task<IReadOnlyList<MemoryRecord>> NearAsync(
        string subject, string plugin, MemoryRecord saved, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var today = Day(_clock.GetUtcNow(), zone);
        var standing = (await _memories.ListAsync(subject, plugin, cancellationToken))
            .Where(m => m.Key != saved.Key && m.WrittenAt <= saved.WrittenAt && CanEnd(m) && !m.ExpiredOn(today)).ToList();
        if (standing.Count <= Nearest)
            return standing;

        var found = (await _search.FindAsync(new MemoryFind(subject, plugin, saved.Summary, MemorySearchCallers.Recall, Nearest * 2), cancellationToken))
            .Select(m => m.Memory.Key).ToList();
        return [.. standing.OrderBy(m => found.IndexOf(m.Key) is >= 0 and var at ? at : int.MaxValue).Take(Nearest)];
    }

    private static bool CanEnd(MemoryRecord line) =>
        line is { Always: true, Private: false, Page: false, Until: null, Body.Length: 0, Files: null or { Count: 0 } };

    private async Task EndAsync(
        string subject, string plugin, MemoryRecord saved, IReadOnlyList<MemoryRecord> near, IReadOnlyList<int> outdated, TimeZoneInfo zone,
        CancellationToken cancellationToken)
    {
        var last = Day(saved.WrittenAt, zone).AddDays(-1);
        var ended = 0;
        // The question took a while: a line that was changed or removed since is left as it is, and all of them are when the new one is gone.
        if (outdated.Count > 0 && await _memories.GetAsync(subject, plugin, saved.Key, cancellationToken) is { } still && still.Summary == saved.Summary)
            foreach (var line in outdated.Select(n => near[n - 1]))
                if (await _memories.GetAsync(subject, plugin, line.Key, cancellationToken) is { } now && CanEnd(now) && now.Summary == line.Summary
                    && await _memories.WriteAsync(subject, now with { Until = last }, cancellationToken))
                    ended++;
        _logger.LogInformation("A saved line of {Agent} was held against {Near} others and ended {Ended}", plugin, near.Count, ended);
    }

    private static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>The numbers <paramref name="answer"/> names, of 1 to <paramref name="count"/>. Anything but numbers alone names none.</summary>
    internal static IReadOnlyList<int> Read(string? answer, int count) =>
        answer?.Trim() is { } text && NumbersAlone().IsMatch(text)
            ? [.. Number().Matches(text).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).Where(n => n >= 1 && n <= count).Distinct()]
            : [];

    [GeneratedRegex(@"^\d{1,3}(\s*(,|and|\s)\s*\d{1,3})*\.?$")]
    private static partial Regex NumbersAlone();

    [GeneratedRegex(@"\d{1,3}")]
    private static partial Regex Number();

    /// <summary>The question, which <c>tools/memory-change</c> reads out of this file and measures.</summary>
    internal static string Question(string saved, IReadOnlyList<MemoryRecord> near) =>
        Question(saved, string.Join('\n', near.Select((m, i) => $"{i + 1}. {m.Summary}")));

    private static string Question(string saved, string near) =>
        $"""
        A person's assistant keeps short lines about them. A new line was just saved:

        {saved}

        These older lines are the nearest to it:

        {near}

        Which older lines are no longer true, now that the new line is?

        - A line is no longer true when the new line gives another value for the same thing, says that it ended, or corrects it.
        - A line that is about someone or something else, or about another side of the same thing, is still true. So is one that says the same as the new line.
        - A line of which only a part changed is still needed: do not name it.
        - A line that names nobody is about the person. What happens to a friend or a relative changes nothing in it.
        - A plan, a wish, an exception or a single occasion changes nothing.
        - Reply with the numbers alone, such as: 2
        - When all of them are still true, reply: none
        """;

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
