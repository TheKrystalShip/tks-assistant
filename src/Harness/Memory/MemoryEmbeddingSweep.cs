using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;

using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Embeds the memory entries that have no vector of what they say now, every <see cref="HarnessOptions.MemoryEmbedInterval"/>,
/// so an entry is found by meaning soon after it is written: the host's half of the search by meaning, which an app does
/// itself when it is idle. Each person's entries are embedded newest first, up to <see cref="Batch"/> a pass; a pass ends
/// when the embedding model is not ready and the next takes up what waits. With no embedding model it never runs.
/// </summary>
internal sealed class MemoryEmbeddingSweep(
    IMemoryStore memories, MemorySearch search, ITextEmbedder embedder, IOptions<HarnessOptions> options,
    ILogger<MemoryEmbeddingSweep> logger) : BackgroundService
{
    /// <summary>The most entries of one person's a pass embeds.</summary>
    internal const int Batch = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.MemoryEmbedInterval;
        if (embedder.Model is null || interval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Embedding the waiting memory entries failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One pass: answers how many entries it embedded and how many still wait.</summary>
    internal async Task<(int Embedded, int Waiting)> SweepAsync(CancellationToken cancellationToken)
    {
        int embedded = 0, waiting = 0;
        foreach (var (person, agent) in await memories.OwnersAsync(cancellationToken))
        {
            var (made, left) = await search.EmbedWaitingAsync(person, agent, Batch, cancellationToken);
            embedded += made;
            waiting += left;
            // The embedding model is not ready: the next pass takes up the rest.
            if (made == 0 && left > 0)
                break;
        }

        if (embedded > 0)
            logger.LogInformation("Embedded {Count} memory entries, {Waiting} wait", embedded, waiting);
        return (embedded, waiting);
    }
}
