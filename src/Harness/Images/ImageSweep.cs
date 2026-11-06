using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Images;

/// <summary>
/// Removes the pictures nobody decided on once they are older than their retention, on every interval of
/// <see cref="ImageOptions.SweepInterval"/>. The first sweep runs at start, so a harness that was down past
/// a deadline does not hold the picture a day longer.
/// </summary>
internal sealed class ImageSweep(ImageService images, IOptions<ImageOptions> options, ILogger<ImageSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.SweepInterval;
        if (interval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                if (await images.SweepAsync(stoppingToken) is > 0 and var removed)
                    logger.LogInformation("Removed {Count} undecided pictures past their retention", removed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Sweeping the undecided pictures failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
