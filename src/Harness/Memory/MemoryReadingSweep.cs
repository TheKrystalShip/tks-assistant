using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Reads the pictures people shared into their memory while the language model has nothing else to do: the host's half of
/// what an app does when the phone is idle. Every <see cref="HarnessOptions.MemoryReadInterval"/>, while no slot runs or
/// queues a request, it reads each person's entries that hold pictures and have not been read, newest first, one at a time,
/// looking again before each whether the model is still idle. A reading takes the agent's slot, so the agent's prompt is
/// warmed again after. A reading that fails is tried again after <see cref="Retry"/>, not on every pass.
/// </summary>
internal sealed class MemoryReadingSweep(
    IMemoryStore memories, LocalHarness harness, IBackendScheduler scheduler, ProfileRegistry registry, ProfileWarmer warmer,
    IOptions<HarnessOptions> options, IBackendPresence presence, TimeProvider clock, ILogger<MemoryReadingSweep> logger) : BackgroundService
{
    /// <summary>How long a reading that failed waits before it is tried again.</summary>
    internal static readonly TimeSpan Retry = TimeSpan.FromHours(1);

    private readonly Dictionary<(string Person, string Agent, string Key), DateTimeOffset> _failed = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.MemoryReadInterval;
        if (interval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reading what people shared failed");
            }
        }
    }

    /// <summary>Whether the language model is there with nothing running or waiting on any slot. One that is away is left so.</summary>
    internal bool Idle => presence.Present && scheduler.State.Slots.All(s => s.Active == 0 && s.Queued == 0);

    /// <summary>One pass: answers how many entries it read.</summary>
    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var read = 0;
        var agents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (person, agent) in await memories.OwnersAsync(cancellationToken))
        {
            // The agent's knowledge is no person's and holds no pictures to read.
            if (MemoryOwners.IsKnowledge(person))
                continue;
            var waiting = (await memories.ListAsync(person, agent, cancellationToken))
                .Where(m => !m.Private && m.ReadAt is null && (m.Files ?? []).Any(f => f.Kind == TurnAttachment.Image))
                .OrderByDescending(m => m.WrittenAt);
            foreach (var entry in waiting)
            {
                if (!Idle)
                    return Done(read, agents);
                var at = (person, agent, entry.Key);
                if (_failed.TryGetValue(at, out var after) && clock.GetUtcNow() < after)
                    continue;

                var answer = await harness.ReadMemoryAsync(agent, person, entry.Key, cancellationToken);
                agents.Add(agent);
                if (answer.Refusal is { } refusal)
                {
                    _failed[at] = clock.GetUtcNow() + Retry;
                    logger.LogInformation("Could not read the pictures of a memory entry of {Agent}: {Reason}", agent, refusal.Message);
                    continue;
                }

                _failed.Remove(at);
                read++;
            }
        }

        return Done(read, agents);
    }

    // The agents whose slots read a picture have their prompts warmed again for their next turn.
    private int Done(int read, HashSet<string> agents)
    {
        foreach (var agent in agents)
        {
            if (registry.Current(agent) is { } profile)
                warmer.Warm(profile);
        }

        if (read > 0)
            logger.LogInformation("Read the pictures of {Count} memory entries", read);
        return read;
    }
}
