using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Past;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Reads the conversations that were stored before they were searched into the search, every <see cref="PastOptions.IndexInterval"/> while
/// nobody uses the assistant: the host's half of what an app does when it is idle. A pass reads about <see cref="PastOptions.IndexTurns"/>
/// turns and looks again before each piece of one whether the model is still idle. Their vectors follow with the memory's
/// (<see cref="MemoryEmbeddingSweep"/>), after everything else that waits for one, so a pass adds no more than it can carry.
/// </summary>
internal sealed class PastSweep(
    PastRunner runner, IBackendScheduler scheduler, IOptions<HarnessOptions> options, TimeProvider clock, ILogger<PastSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var past = options.Value.PastConversations;
        if (!past.Enabled || past.IndexInterval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(past.IndexInterval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reading the stored conversations into the search failed");
            }
        }
    }

    // Nothing here asks the model, so one that is away is as idle as one with nothing to do.
    private bool Idle => scheduler.State.Slots.All(s => s.Active == 0 && s.Queued == 0);

    /// <summary>One pass: answers how many turns it put into the search.</summary>
    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var read = await runner.ReadAsync(null, null, options.Value.PastConversations.IndexTurns, () => Idle, cancellationToken);
        if (read > 0)
            logger.LogInformation("Read {Count} turns of stored conversations into the search", read);
        return read;
    }
}
