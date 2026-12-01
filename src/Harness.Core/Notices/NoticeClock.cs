using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TheKrystalShip.Harness.Notices;

/// <summary>
/// Says when a notice held for quiet hours becomes due: it sleeps until the next one, at most a minute, and looks again
/// whenever a notice with a time ahead is made. A harness that was down says what fell due meanwhile once.
/// </summary>
internal sealed class NoticeClock(NoticeBook book, TimeProvider clock, ILogger<NoticeClock> logger) : BackgroundService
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
                    next = book.PublishDue(now);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not read the notices that are due");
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
