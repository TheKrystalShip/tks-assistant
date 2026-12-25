using Microsoft.Extensions.Logging;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Reads the conversations that were stored before they were searched into the search, a conversation at a time, while nobody uses the
/// assistant: a host from its timer, an app when it is idle. A conversation is read whole or not at all.
/// </summary>
internal sealed class PastRunner(PastIndex index, EmbeddingEngine engine, ILogger<PastRunner> logger)
{
    // A conversation that could not be read is not tried again until the harness starts anew: it would fail the same way every minute.
    private readonly HashSet<(string, string)> _failed = [];

    /// <summary>
    /// Reads conversations, the newest first, until about <paramref name="turns"/> turns are in or <paramref name="mayGoOn"/> says no more;
    /// answers how many turns it put in. Of one person under one agent, or everyone's.
    /// </summary>
    public int Read(string? plugin, string? subject, int turns, Func<bool>? mayGoOn, CancellationToken cancellationToken)
    {
        var (read, gone) = (0, 0);
        foreach (var waiting in index.Waiting(plugin, subject))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // What a conversation holds counts, whether it may be found or not, or one of nothing to find would never end a pass.
            if (gone >= turns || mayGoOn?.Invoke() == false)
                break;
            lock (_failed)
                if (_failed.Contains((waiting.Plugin, waiting.ConversationId)))
                    continue;
            try
            {
                read += index.ReadStored(waiting.Plugin, waiting.ConversationId);
                gone += waiting.Turns;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_failed)
                    _failed.Add((waiting.Plugin, waiting.ConversationId));
                logger.LogWarning(ex, "A conversation of {Agent} could not be read into the search of past conversations", waiting.Plugin);
            }
        }

        return read;
    }

    /// <summary>
    /// One bounded pass for an app: puts up to about <paramref name="limit"/> of the person's stored turns into the search, then embeds up
    /// to <paramref name="limit"/> of the turns' passages that have no vector. Answers how many it embedded and how many still wait,
    /// the turns not read yet among them; a <paramref name="limit"/> of 0 only counts.
    /// </summary>
    public async Task<(int Indexed, int Waiting)> IndexAsync(string plugin, string subject, int limit, CancellationToken cancellationToken)
    {
        var owner = new ItemOwner(subject, plugin);
        var embedded = 0;
        if (limit > 0 && index.IsOn(plugin, subject))
        {
            Read(plugin, subject, limit, null, cancellationToken);
            embedded = (await engine.EmbedItemsAsync(owner, limit, ItemKinds.ConversationTurn, cancellationToken)).Embedded;
        }

        return (embedded, engine.ItemsWaiting(owner, ItemKinds.ConversationTurn) + index.Waiting(plugin, subject).Sum(c => c.Turns));
    }
}
