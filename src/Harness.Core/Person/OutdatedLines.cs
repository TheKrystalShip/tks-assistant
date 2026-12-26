using System.Globalization;
using System.Text.RegularExpressions;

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
/// so no conversation is slowed by it. What still waits when the harness stops is not asked later: the lines stand as they were saved.
/// </para>
/// <para>
/// <b>Only a line that is one line can end</b>: an entry with a text, a file or a last day of its own, a page and a private entry are the
/// person's papers, and one sentence about them does not settle what they hold.
/// </para>
/// </remarks>
internal sealed partial class OutdatedLines(
    IMemoryStore memories, MemorySearch search, IBackendScheduler scheduler, IOptions<HarnessOptions> options, TimeProvider clock,
    ILogger<OutdatedLines> logger) : IDisposable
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
    private static readonly TimeSpan GiveUp = TimeSpan.FromHours(12);

    private readonly Lock _gate = new();
    private readonly List<Task> _tasks = [];
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>Starts the question for the line <paramref name="key"/>, which was just saved; its days are those of <paramref name="zone"/>.</summary>
    public void Saved(string subject, string plugin, string key, TimeZoneInfo zone)
    {
        if (!options.Value.MemoryChanges)
            return;
        lock (_gate)
        {
            _tasks.RemoveAll(t => t.IsCompleted);
            _tasks.Add(Task.Run(async () =>
            {
                try
                {
                    // One at a time: the second of two lines saved together is held against what the first one left.
                    await _one.WaitAsync(_shutdown.Token);
                    try
                    {
                        await RunAsync(subject, plugin, key, zone, _shutdown.Token);
                    }
                    finally
                    {
                        _one.Release();
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Which saved lines of {Agent} a new one makes untrue could not be told", plugin);
                }
            }));
        }
    }

    /// <summary>Completes when no question is waiting or running.</summary>
    public Task IdleAsync()
    {
        lock (_gate)
            return Task.WhenAll([.. _tasks]);
    }

    private async Task RunAsync(string subject, string plugin, string key, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var until = clock.GetUtcNow() + GiveUp;
        while (true)
        {
            // Read again before each request: the person may have changed or removed a line while a slot was waited for.
            if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { } saved)
                return;
            var near = await NearAsync(subject, plugin, saved, zone, cancellationToken);
            if (near.Count == 0)
                return;

            var answer = await scheduler.ChatAsideAsync(
                null, [LlmMessage.User(Question(saved.Summary, near))], new LlmRequestOptions { Think = true, MaxTokens = Tokens },
                options.Value.PastConversations.SlotQuiet, Within, cancellationToken);
            if (answer is not null)
            {
                await EndAsync(subject, plugin, saved, near, Read(answer.Content, near.Count), zone, cancellationToken);
                return;
            }

            if (clock.GetUtcNow() >= until)
            {
                logger.LogInformation("No slot was free to tell which saved lines of {Agent} a new one makes untrue; they stand", plugin);
                return;
            }

            await Task.Delay(Again, clock, cancellationToken);
        }
    }

    // The lines the search finds nearest, then the newest of the rest: a line in quite other words may be about the same thing.
    private async Task<IReadOnlyList<MemoryRecord>> NearAsync(
        string subject, string plugin, MemoryRecord saved, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var today = Day(clock.GetUtcNow(), zone);
        var standing = (await memories.ListAsync(subject, plugin, cancellationToken))
            .Where(m => m.Key != saved.Key && m.WrittenAt <= saved.WrittenAt && CanEnd(m) && !m.ExpiredOn(today)).ToList();
        if (standing.Count <= Nearest)
            return standing;

        var found = (await search.FindAsync(new MemoryFind(subject, plugin, saved.Summary, MemorySearchCallers.Recall, Nearest * 2), cancellationToken))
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
        if (outdated.Count > 0 && await memories.GetAsync(subject, plugin, saved.Key, cancellationToken) is { } still && still.Summary == saved.Summary)
            foreach (var line in outdated.Select(n => near[n - 1]))
                if (await memories.GetAsync(subject, plugin, line.Key, cancellationToken) is { } now && CanEnd(now) && now.Summary == line.Summary
                    && await memories.WriteAsync(subject, now with { Until = last }, cancellationToken))
                    ended++;
        logger.LogInformation("A saved line of {Agent} was held against {Near} others and ended {Ended}", plugin, near.Count, ended);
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
