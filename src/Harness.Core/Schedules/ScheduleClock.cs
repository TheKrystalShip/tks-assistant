using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TheKrystalShip.Harness.Schedules;

/// <summary>
/// Fires the schedules of this harness's conversations when they are due: it sleeps until the next one, at most a minute,
/// and looks again whenever a schedule is made or removed. A harness that was down fires what fell due meanwhile once.
/// </summary>
internal sealed class ScheduleClock(ScheduleBook book, TimeProvider clock, ILogger<ScheduleClock> logger) : BackgroundService
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _changed = new(0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        book.Changed += Nudge;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = clock.GetUtcNow();
                DateTimeOffset? next;
                try
                {
                    next = await book.FireDueAsync(now, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not read the schedules");
                    next = null;
                }

                var wait = next is { } due && due - now < Longest ? due - now : Longest;
                if (wait < TimeSpan.FromSeconds(1))
                    wait = TimeSpan.FromSeconds(1);
                using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(wait, clock, round.Token), _changed.WaitAsync(round.Token));
                round.Cancel();
                stoppingToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            book.Changed -= Nudge;
        }
    }

    private void Nudge() => _changed.Release();
}
