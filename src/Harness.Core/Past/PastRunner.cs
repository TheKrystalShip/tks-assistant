using System.Diagnostics;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// The work on the search that takes more than one short piece. It reads the conversations that were stored before they were searched, a
/// piece at a time, while nobody uses the assistant: a host from its timer, an app when it is idle. And it takes the words that are owed
/// to leave (<see cref="PastIndex"/>) at once, in pieces with room between them for whoever else writes.
/// </summary>
internal sealed class PastRunner
{
    /// <summary>What could not be read is tried again after this: at once it would fail the same way, every minute.</summary>
    internal static readonly TimeSpan TriedAgainAfter = TimeSpan.FromHours(1);

    private readonly PastIndex _index;
    private readonly EmbeddingEngine _engine;
    private readonly TimeProvider _clock;
    private readonly ILogger<PastRunner> _logger;
    private readonly Dictionary<(string, string), DateTimeOffset> _failed = [];
    private readonly Lock _gate = new();
    private Task _settling = Task.CompletedTask;
    private bool _owes, _running;

    public PastRunner(PastIndex index, EmbeddingEngine engine, TimeProvider clock, ILogger<PastRunner> logger)
    {
        (_index, _engine, _clock, _logger) = (index, engine, clock, logger);
        index.Owes += Settle;
        // What the last run of the harness left owed.
        Settle();
    }

    /// <summary>Ends once nothing is owed: every word that was to leave has left the file.</summary>
    public Task SettledAsync()
    {
        lock (_gate)
            return _settling;
    }

    // Has the words that are owed taken, by the one task that does.
    private void Settle()
    {
        lock (_gate)
        {
            _owes = true;
            if (_running)
                return;
            _running = true;
            _settling = Task.Run(SettleAllAsync);
        }
    }

    private async Task SettleAllAsync()
    {
        while (true)
        {
            lock (_gate)
            {
                if (!_owes)
                {
                    _running = false;
                    return;
                }

                _owes = false;
            }

            try
            {
                for (var (more, began) = (true, 0L); more; await RestAsync(began, CancellationToken.None))
                {
                    began = Stopwatch.GetTimestamp();
                    more = _index.SettlePiece();
                }
            }
            catch (Exception ex)
            {
                // What is owed is still written down, and nothing of it is found: the next act, sweep or start takes it.
                _logger.LogWarning(ex, "What left the search of past conversations could not be cleared from it yet");
            }
        }
    }

    // Between two pieces the database is free for as long as the last one held it: the stores that ask it for its lock again and again get
    // it within a few tries, and one who reads what stood before is through.
    private static Task RestAsync(long began, CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(Math.Max(5, Stopwatch.GetElapsedTime(began).TotalMilliseconds)), cancellationToken);

    /// <summary>
    /// Reads conversations, the newest first, until about <paramref name="turns"/> turns are in or <paramref name="mayGoOn"/> says no more;
    /// answers how many turns it put in. Of one person under one agent, or everyone's.
    /// </summary>
    public async Task<int> ReadAsync(string? plugin, string? subject, int turns, Func<bool>? mayGoOn, CancellationToken cancellationToken)
    {
        Settle();
        var (read, gone) = (0, 0);
        foreach (var waiting in _index.Waiting(plugin, subject))
        {
            if (Failed(waiting.Plugin, waiting.ConversationId))
                continue;
            for (var more = true; more;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // What a conversation holds counts, whether it may be found or not, or one of nothing to find would never end a pass.
                if (gone >= turns || mayGoOn?.Invoke() == false)
                    return read;
                try
                {
                    var began = Stopwatch.GetTimestamp();
                    var piece = _index.ReadPiece(waiting.Plugin, waiting.ConversationId);
                    (read, gone, more) = (read + piece.Put, gone + piece.Seen, piece.More);
                    await RestAsync(began, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (_gate)
                        _failed[(waiting.Plugin, waiting.ConversationId)] = _clock.GetUtcNow();
                    _logger.LogWarning(ex, "A conversation of {Agent} could not be read into the search of past conversations", waiting.Plugin);
                    break;
                }
            }
        }

        return read;
    }

    private bool Failed(string plugin, string conversationId)
    {
        lock (_gate)
            return _failed.TryGetValue((plugin, conversationId), out var at) && _clock.GetUtcNow() - at < TriedAgainAfter;
    }

    /// <summary>
    /// One bounded pass for an app: puts up to about <paramref name="limit"/> of the person's stored turns into the search, then embeds up
    /// to <paramref name="limit"/> of the turns' passages and sentences that have no vector. Answers how many it embedded and how many still wait,
    /// the turns not read yet among them; a <paramref name="limit"/> of 0 only counts.
    /// </summary>
    public async Task<(int Indexed, int Waiting)> IndexAsync(string plugin, string subject, int limit, CancellationToken cancellationToken)
    {
        var owner = new ItemOwner(subject, plugin);
        var embedded = 0;
        if (limit > 0 && _index.IsOn(plugin, subject))
        {
            await ReadAsync(plugin, subject, limit, null, cancellationToken);
            embedded = (await _engine.EmbedItemsAsync(owner, limit, ItemKinds.ConversationTurn, cancellationToken)).Embedded;
        }

        return (embedded, _engine.ItemsWaiting(owner, ItemKinds.ConversationTurn) + _index.Waiting(plugin, subject).Sum(c => c.Turns));
    }
}
