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
/// itself when it is idle. Every owner's passages are embedded newest first, in the engine's batches; a pass ends when
/// none waits or the embedding model is not ready, and the next takes up what waits. With no embedding model it never runs.
/// </summary>
internal sealed class MemoryEmbeddingSweep(
    MemorySearch search, ITextEmbedder embedder, IOptions<HarnessOptions> options,
    ILogger<MemoryEmbeddingSweep> logger) : BackgroundService
{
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
        var (embedded, waiting) = await search.EmbedAllWaitingAsync(cancellationToken);

        if (embedded > 0)
            logger.LogInformation("Embedded {Count} passages of the memory and the knowledge, {Waiting} wait", embedded, waiting);
        return (embedded, waiting);
    }
}
