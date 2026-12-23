using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness;

/// <summary>
/// Asks the backend on a timer whether it restarted, so a restart is noticed, and every known prompt
/// warmed again, while no one is talking; and inspects the served model against the declared profile,
/// which a backend that probes does again only when it serves another model.
/// </summary>
internal sealed class BackendWatchWorker(
    IBackendScheduler scheduler, ModelIdentity model, IOptions<HarnessOptions> options, IBackendPresence presence, ILogger<BackendWatchWorker> logger)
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
        // A backend that is away is not asked, and its return is no restart.
        using var present = presence.TryEnter();
        if (present is null)
            return true;

        try
        {
            await scheduler.CheckBackendAsync(stoppingToken);
            await model.CheckAsync(stoppingToken);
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
