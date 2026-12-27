using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Voice;

/// <summary>Ends the voice sessions whose page has been gone too long, so a closed page's session does not stay open.</summary>
internal sealed class VoiceSweep(VoiceDesk desk, IOptions<HarnessOptions> options) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.VoiceGone <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            desk.Sweep();
    }
}
