using System.Net;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// When an agent's definition is read again after a read that failed: soon while nobody answers, since what the harness
/// reads from starts after it, and at the retry interval once somebody has answered with an error.
/// </summary>
public sealed class DefinitionRetryTests
{
    private static readonly TimeSpan[] Growing =
        [.. new[] { 1, 2, 4, 8, 16, 30, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    private static async Task<List<TimeSpan>> WaitsAsync(McpWorld world, int reads)
    {
        var waits = new List<TimeSpan>();
        for (var i = 0; i < reads; i++)
        {
            (await world.Definitions.ReadAsync("sample", CancellationToken.None)).Problem.Should().NotBeNull();
            waits.Add(world.Definitions.NextRead("sample"));
        }

        return waits;
    }

    [Fact]
    public async Task A_header_source_nobody_listens_at_is_asked_again_after_a_second_and_then_twice_as_long()
    {
        await using var world = new McpWorld();
        world.Source.Absent = true;

        (await WaitsAsync(world, Growing.Length)).Should().Equal(Growing);
    }

    [Fact]
    public async Task An_agents_server_nobody_listens_at_is_asked_the_same_way()
    {
        await using var world = new McpWorld();
        world.Tap.Before = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");

        (await WaitsAsync(world, Growing.Length)).Should().Equal(Growing);
    }

    [Fact]
    public async Task One_that_answers_with_an_error_waits_the_whole_interval()
    {
        await using var world = new McpWorld();
        world.Source.Down = true;

        (await WaitsAsync(world, 2)).Should().AllBeEquivalentTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_answer_of_any_kind_starts_the_waits_over()
    {
        await using var world = new McpWorld();
        world.Source.Absent = true;
        await WaitsAsync(world, 3);

        world.Source.Absent = false;
        world.Source.Down = true;
        await WaitsAsync(world, 1);
        world.Source.Down = false;
        world.Source.Absent = true;
        (await WaitsAsync(world, 1)).Should().Equal(TimeSpan.FromSeconds(1));

        world.Source.Absent = false;
        await world.ReadyAsync();
        world.Definitions.NextRead("sample").Should().BeGreaterThan(TimeSpan.FromSeconds(30), "the definition is trusted");
        world.Source.Absent = true;
        (await WaitsAsync(world, 1)).Should().Equal(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task The_first_turn_is_answered_at_the_first_look_after_a_late_header_source_appears()
    {
        var clock = new WatchedClock();
        await using var world = new McpWorld(
            harnessServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            },
            settings: new Dictionary<string, string?> { ["Assistant:Background"] = "true", ["Assistant:WorkInterval"] = "06:00:00" },
            sourceAbsent: true);
        world.Harness.Scheduler.Enqueue(Steps.Say("Good morning."));

        await clock.SetAsync(TimeSpan.FromSeconds(1));
        await using (var early = await world.OpenTurnAsync(null, messageId: "early"))
            early.Response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the agent has no definition yet");
        clock.Advance(TimeSpan.FromSeconds(1));
        await clock.SetAsync(TimeSpan.FromSeconds(2));
        world.Source.Absent = false;
        clock.Advance(TimeSpan.FromSeconds(2));

        await Eventually.Holds(() => world.Definitions.All().Single(a => a.Id == "sample").ProfileHash is not null, "the definition is read");
        await using var stream = await world.OpenTurnAsync(null);
        (await stream.ReadToEndAsync()).Last().Type.Should().Be(FrameTypes.TurnFinal);
    }

    /// <summary>A clock a test moves, which says when something waits on it for a given time.</summary>
    private sealed class WatchedClock() : FakeTimeProvider(new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero))
    {
        private readonly Lock _gate = new();
        private readonly List<TimeSpan> _set = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            lock (_gate)
                _set.Add(dueTime);
            return timer;
        }

        /// <summary>Waits until something waits on the clock for <paramref name="due"/>, so moving the clock by it reaches that wait.</summary>
        public Task SetAsync(TimeSpan due) => Eventually.Holds(
            () =>
            {
                lock (_gate)
                    return _set.Contains(due);
            },
            $"something waits for {due}");
    }
}
