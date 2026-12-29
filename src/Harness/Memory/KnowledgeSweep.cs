using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Keeps every agent's knowledge read: every <see cref="HarnessOptions.KnowledgeReadInterval"/>, and soon after a page
/// writes or asks for a source to be read again, it reconciles the sources, embeds what waits and describes pictures
/// while no slot of the language model runs or queues a request (<see cref="KnowledgeRunner"/>). A picture reading takes the
/// agent's slot, so its prompt is warmed again after. A person's own folders are watched (<see cref="FolderWatch"/>), and read when one of them changed.
/// </summary>
internal sealed class KnowledgeSweep(
    LocalHarness harness, AgentKnowledge knowledge, IBackendScheduler scheduler, ProfileRegistry registry, ProfileWarmer warmer,
    IOptions<HarnessOptions> options, IBackendPresence presence, EmbeddingEngine engine, TimeProvider clock, ILogger<KnowledgeSweep> logger) : BackgroundService
{
    private static readonly TimeSpan LeastRest = TimeSpan.FromSeconds(5), MostRest = TimeSpan.FromSeconds(30);

    // A folder that takes long to go through is gone through less often. A pass that read a new folder says nothing of that, so no rest is long.
    internal static TimeSpan Rest(TimeSpan took) => took * 10 < LeastRest ? LeastRest : took * 10 > MostRest ? MostRest : took * 10;

    /// <summary>The most pictures one pass describes.</summary>
    private const int PicturesPerPass = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.KnowledgeReadInterval;
        if (interval <= TimeSpan.Zero)
            return;
        using var watch = options.Value.PersonFiles ? new FolderWatch(engine, knowledge) : null;
        // What changed while the harness was not there is read as it starts.
        if (watch is not null)
            knowledge.Wake();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await knowledge.WaitAsync(interval, stoppingToken);
                var began = clock.GetTimestamp();
                await SweepAsync(stoppingToken);
                if (watch is not null)
                {
                    watch.Follow();
                    // A download writes without a pause, and each pass goes through the whole of a folder.
                    await Task.Delay(Rest(clock.GetElapsedTime(began)), clock, stoppingToken);
                }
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

    /// <summary>Whether the language model is there with nothing running or waiting on any slot. One that is away is left so.</summary>
    internal bool Idle => presence.Present && scheduler.State.Slots.All(s => s.Active == 0 && s.Queued == 0);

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
