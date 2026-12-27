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
/// <remarks>
/// A backend that does not answer is most often loading its model, and whoever speaks first pays for the prompts that are not
/// warm by then. So it is looked at every <see cref="WhileUnanswered"/> until it answers, for <see cref="Patience"/> at most.
/// </remarks>
internal sealed class BackendWatchWorker(
    IBackendScheduler scheduler, IBackendTopology topology, ModelIdentity model, IOptions<HarnessOptions> options, IBackendPresence presence,
    TimeProvider clock, ILogger<BackendWatchWorker> logger)
    : BackgroundService
{
    internal static readonly TimeSpan WhileUnanswered = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private bool _inspected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One look at start, so the status is measured without waiting for a turn or a tick.
        if (!await CheckAsync(stoppingToken))
            return;

        var interval = options.Value.BackendCheckInterval;
        if (interval <= TimeSpan.Zero)
            return;

        var answered = clock.GetTimestamp();
        do
        {
            if (!topology.Unanswered)
                answered = clock.GetTimestamp();
            var loading = topology.Unanswered && clock.GetElapsedTime(answered) < Patience && WhileUnanswered < interval;
            await Task.Delay(loading ? WhileUnanswered : interval, clock, stoppingToken);
        }
        while (await CheckAsync(stoppingToken));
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
            // One inspection of a server that does not answer says that nothing is known of its model; more say nothing new.
            if (_inspected && topology.Unanswered)
                return true;
            _inspected = true;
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
