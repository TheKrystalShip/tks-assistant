using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness;

/// <summary>
/// Asks the backend on a timer whether it restarted, so a restart is noticed, and every known prompt
/// warmed again, while no one is talking.
/// </summary>
internal sealed class BackendWatchWorker(
    IBackendScheduler scheduler, IOptions<HarnessOptions> options, ILogger<BackendWatchWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One look at start, so the status is measured without waiting for a turn or a tick.
        if (!await CheckAsync(stoppingToken))
            return;

        var interval = options.Value.BackendCheckInterval;
        if (interval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!await CheckAsync(stoppingToken))
                return;
        }
    }

    // False when the host is stopping.
    private async Task<bool> CheckAsync(CancellationToken stoppingToken)
    {
        try
        {
            await scheduler.CheckBackendAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            // The next tick asks again.
            logger.LogWarning(ex, "Checking the backend failed");
        }

        return true;
    }
}
