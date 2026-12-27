using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>How often the harness looks at its model server while nobody talks.</summary>
public sealed class BackendWatchTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_server_that_is_loading_is_looked_at_until_it_answers_and_then_at_the_usual_pace()
    {
        await using var fx = new HarnessFixture();
        await Eventually.Holds(() => fx.Scheduler.BackendChecks == 1, "the harness's own watcher has had its one look");
        fx.Topology.Unanswered = true;
        var clock = new WatchedClock();
        using var watch = new BackendWatchWorker(
            fx.Scheduler, fx.Topology, fx.Services.GetRequiredService<ModelIdentity>(),
            Options.Create(new HarnessOptions { BackendCheckInterval = Interval }),
            fx.Services.GetRequiredService<IBackendPresence>(), clock, NullLogger<BackendWatchWorker>.Instance);

        await watch.StartAsync(CancellationToken.None);
        await clock.SetAsync(BackendWatchWorker.WhileUnanswered);
        fx.Scheduler.BackendChecks.Should().Be(2);

        fx.Topology.Unanswered = false;
        clock.Advance(BackendWatchWorker.WhileUnanswered);
        await clock.SetAsync(Interval);
        fx.Scheduler.BackendChecks.Should().Be(3, "it was looked at again a moment later");

        await watch.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_server_that_stays_away_is_looked_at_at_the_usual_pace_again()
    {
        await using var fx = new HarnessFixture();
        fx.Topology.Unanswered = true;
        var clock = new WatchedClock();
        using var watch = new BackendWatchWorker(
            fx.Scheduler, fx.Topology, fx.Services.GetRequiredService<ModelIdentity>(),
            Options.Create(new HarnessOptions { BackendCheckInterval = Interval }),
            fx.Services.GetRequiredService<IBackendPresence>(), clock, NullLogger<BackendWatchWorker>.Instance);

        await watch.StartAsync(CancellationToken.None);
        await clock.SetAsync(BackendWatchWorker.WhileUnanswered);
        clock.Advance(BackendWatchWorker.Patience);

        await clock.SetAsync(Interval);
        await watch.StopAsync(CancellationToken.None);
    }
}
