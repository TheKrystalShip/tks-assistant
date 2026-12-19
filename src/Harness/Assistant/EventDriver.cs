using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Events;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Follows what people subscribed to: it polls each subscription when the server asked it to, keeps a stream open for each
/// one delivered by push, and looks again whenever a subscription is made or removed or a person's access is back, which
/// resumes the subscriptions a lasting refusal had suspended.
/// </summary>
internal sealed class EventDriver(
    EventBook book, AgentHeaders headers, IOptions<AssistantOptions> options, TimeProvider clock, ILogger<EventDriver> logger) : BackgroundService
{
    private readonly SemaphoreSlim _asked = new(0);
    private readonly SemaphoreSlim _pass = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Background)
            return;

        void Ask() => _asked.Release();
        void AskPerson(string _) => _asked.Release();
        book.Changed += Ask;
        headers.Resumed += AskPerson;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var next = await PassAsync(stoppingToken);
                var wait = next is { } due && due - clock.GetUtcNow() is var left && left < options.Value.WorkInterval
                    ? left
                    : options.Value.WorkInterval;
                if (wait < TimeSpan.FromSeconds(1))
                    wait = TimeSpan.FromSeconds(1);
                using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(wait, clock, round.Token), _asked.WaitAsync(round.Token));
                await round.CancelAsync();
                while (_asked.CurrentCount > 0)
                    await _asked.WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            book.Changed -= Ask;
            headers.Resumed -= AskPerson;
        }
    }

    /// <summary>One look at every subscription: polls those due and opens the streams that are not open. Internal so a test drives it.</summary>
    internal async Task<DateTimeOffset?> PassAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken);
        try
        {
            await book.KeepStreamsAsync(cancellationToken);
            return await book.PollDueAsync(clock.GetUtcNow(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not follow the event subscriptions");
            return null;
        }
        finally
        {
            _pass.Release();
        }
    }
}
