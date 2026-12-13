using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Keeps every agent's knowledge read: every <see cref="HarnessOptions.KnowledgeReadInterval"/>, and soon after a page
/// writes or asks for a source to be read again, it reconciles the sources, embeds what waits and describes pictures
/// while no slot of the language model runs or queues a request (<see cref="KnowledgeRunner"/>). A picture reading takes the
/// agent's slot, so its prompt is warmed again after.
/// </summary>
internal sealed class KnowledgeSweep(
    LocalHarness harness, AgentKnowledge knowledge, IBackendScheduler scheduler, ProfileRegistry registry, ProfileWarmer warmer,
    IOptions<HarnessOptions> options, ILogger<KnowledgeSweep> logger) : BackgroundService
{
    /// <summary>The most pictures one pass describes.</summary>
    private const int PicturesPerPass = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.KnowledgeReadInterval;
        if (interval <= TimeSpan.Zero)
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await knowledge.WaitAsync(interval, stoppingToken);
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Reading the agents' knowledge failed");
            }
        }
    }

    /// <summary>Whether the language model has nothing running or waiting on any slot.</summary>
    internal bool Idle => scheduler.State.Slots.All(s => s.Active == 0 && s.Queued == 0);

    /// <summary>One pass over every agent's knowledge.</summary>
    internal async Task<KnowledgePass> SweepAsync(CancellationToken cancellationToken)
    {
        var pass = await harness.KnowledgePassAsync(null, PicturesPerPass, () => Idle, cancellationToken);
        if (pass.Described > 0)
        {
            foreach (var agent in knowledge.Agents)
                if (registry.Current(agent) is { } profile)
                    warmer.Warm(profile);
        }

        return pass;
    }
}
