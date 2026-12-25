using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Gpu.Testing;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The language model gives the card up while nobody uses the assistant and comes back for whoever needs it. The broker,
/// the model server's unit and the clock are the test's.
/// </summary>
public sealed class ModelLendingTests
{
    private const string Una = "user-1";

    /// <summary>The model server as a unit the test holds: whether it runs, and whether it will start.</summary>
    private sealed class FakeUnit(bool runs) : IModelUnit
    {
        public bool Runs { get; set; } = runs;
        public bool Refuses { get; set; }
        public TaskCompletionSource? HoldStop { get; set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }

        public Task<bool> RunsAsync(CancellationToken cancellationToken) => Task.FromResult(Runs);

        public async Task<bool> StopAsync(CancellationToken cancellationToken)
        {
            Stops++;
            if (HoldStop is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            if (Refuses)
                return false;
            Runs = false;
            return true;
        }

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            if (!Refuses)
                Runs = true;
            return Task.FromResult(!Refuses);
        }
    }

    private sealed class World : IAsyncDisposable
    {
        public World(bool runs = true, bool holdReturns = false)
        {
            Unit = new FakeUnit(runs);
            Lender = new FakeGpuLender { HoldReturns = holdReturns };
            Fx = new HarnessFixture(configure: builder =>
            {
                builder.Services.RemoveAll<IBackendPresence>();
                builder.Services.AddSingleton(provider => new ModelLending(
                    new ModelLendingOptions { Unit = "model.service" },
                    Lender, Unit, _ => Task.FromResult<bool?>(Busy), provider.GetRequiredService<VoiceSessions>(),
                    Clock, NullLogger<ModelLending>.Instance));
                builder.Services.AddSingleton<IBackendPresence>(provider => provider.GetRequiredService<ModelLending>());
                builder.Services.AddHostedService(provider => provider.GetRequiredService<ModelLending>());
                // Its look at the backend is a request like any other, at a moment of its own.
                builder.Services.Remove(builder.Services.Single(d => d.ImplementationType == typeof(BackendWatchWorker)));
            });
        }

        /// <summary>The clock lending goes by, whose timers fire when the test moves it.</summary>
        public FakeTimeProvider Clock { get; } = new();

        public HarnessFixture Fx { get; }
        public FakeUnit Unit { get; }
        public FakeGpuLender Lender { get; }
        public bool Busy { get; set; }
        public ModelLending Lending => Fx.Services.GetRequiredService<ModelLending>();

        /// <summary>Nobody has used the assistant for as long as it takes, and the broker asked for the card.</summary>
        public async Task LendAsync()
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            (await Lender.YieldAsync()).Should().BeTrue();
        }

        public ValueTask DisposeAsync() => Fx.DisposeAsync();
    }

    // ---- lending ------------------------------------------------------------------------------

    [Fact]
    public async Task The_model_is_lent_once_nobody_has_used_the_assistant_for_a_minute()
    {
        await using var world = new World();

        world.Clock.Advance(TimeSpan.FromSeconds(59));
        (await world.Lender.YieldAsync()).Should().BeFalse("the harness has just started, and when the last turn ended is not known");
        world.Unit.Stops.Should().Be(0);

        world.Clock.Advance(TimeSpan.FromSeconds(1));
        (await world.Lender.YieldAsync()).Should().BeTrue();

        world.Unit.Runs.Should().BeFalse();
        world.Lending.Present.Should().BeFalse();
    }

    [Fact]
    public async Task A_turn_that_runs_and_one_that_has_just_ended_keep_the_model()
    {
        await using var world = new World();
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        world.Fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Done."));

        await using var stream = await world.Fx.OpenTurnAsync(hash);
        await stream.NextAsync();
        world.Clock.Advance(TimeSpan.FromHours(1));
        (await world.Lender.YieldAsync()).Should().BeFalse("a turn runs");

        gate.SetResult();
        (await stream.ReadToEndAsync()).Select(f => f.Type).Should().NotContain(FrameTypes.TurnPreparing, "the model was there");
        world.Clock.Advance(TimeSpan.FromSeconds(50));
        (await world.Lender.YieldAsync()).Should().BeFalse("the turn ended fifty seconds ago");

        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.Lender.YieldAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_turn_nobody_started_keeps_the_model_while_it_runs_and_no_longer()
    {
        await using var world = new World();
        world.Clock.Advance(TimeSpan.FromMinutes(1));

        var turn = await world.Lending.AttendAsync(used: false);
        (await world.Lender.YieldAsync()).Should().BeFalse("the turn runs");

        turn.Dispose();
        (await world.Lender.YieldAsync()).Should().BeTrue("it was no use of the assistant");
    }

    [Fact]
    public async Task The_model_says_that_it_is_back()
    {
        await using var world = new World();
        await world.LendAsync();
        var back = new TaskCompletionSource<bool>();
        world.Lending.Returned += () => back.TrySetResult(world.Lending.Present);

        await world.Lender.GiveBack();

        (await back.Task).Should().BeTrue();
    }

    [Fact]
    public async Task An_open_voice_session_keeps_the_model()
    {
        await using var world = new World();
        world.Clock.Advance(TimeSpan.FromMinutes(10));
        var sessions = world.Fx.Services.GetRequiredService<VoiceSessions>();
        sessions.Open("kgsm", Una, new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button }, []);

        (await world.Lender.YieldAsync()).Should().BeFalse();

        sessions.Close("kgsm", Una, VoiceCloseReasons.Gone);
        (await world.Lender.YieldAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_request_of_another_program_keeps_the_model()
    {
        await using var world = new World { Busy = true };
        world.Clock.Advance(TimeSpan.FromMinutes(10));

        (await world.Lender.YieldAsync()).Should().BeFalse();

        world.Busy = false;
        (await world.Lender.YieldAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_server_that_will_not_stop_is_not_lent()
    {
        await using var world = new World();
        world.Clock.Advance(TimeSpan.FromMinutes(10));
        world.Unit.Refuses = true;

        (await world.Lender.YieldAsync()).Should().BeFalse();

        world.Lending.Present.Should().BeTrue();
    }

    // ---- coming back --------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_during_a_loan_says_it_is_getting_ready_and_is_answered_once_the_model_is_back()
    {
        await using var world = new World(holdReturns: true);
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        await world.LendAsync();
        world.Fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using var stream = await world.Fx.OpenTurnAsync(hash);
        (await stream.NextAsync())!.Type.Should().Be(FrameTypes.TurnAdmitted);
        (await stream.NextAsync())!.Type.Should().Be(FrameTypes.TurnPreparing);
        await Eventually.Holds(() => world.Lender.Reclaims == 1, "the card is asked for");
        world.Unit.Starts.Should().Be(0, "the work on the card has not ended");
        world.Fx.Scheduler.Requests.Should().BeEmpty();

        await world.Lender.GiveBack();

        (await stream.ReadToEndAsync())[^1].Str("text").Should().Be("Hello.");
        world.Unit.Runs.Should().BeTrue();
        (await world.Lender.YieldAsync()).Should().BeFalse("the turn has just ended");
    }

    [Fact]
    public async Task A_turn_that_comes_while_the_server_is_being_stopped_waits_for_that_and_takes_it_back()
    {
        await using var world = new World();
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        world.Clock.Advance(TimeSpan.FromMinutes(10));
        world.Unit.HoldStop = new TaskCompletionSource();
        var leaving = world.Lender.YieldAsync();
        world.Fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using var stream = await world.Fx.OpenTurnAsync(hash);
        await stream.NextAsync();
        (await stream.NextAsync())!.Type.Should().Be(FrameTypes.TurnPreparing);
        world.Unit.Starts.Should().Be(0);
        world.Unit.HoldStop.SetResult();

        (await leaving).Should().BeTrue();
        (await stream.ReadToEndAsync())[^1].Str("text").Should().Be("Hello.");
        world.Unit.Starts.Should().Be(1);
    }

    [Fact]
    public async Task A_turn_stopped_while_it_waits_leaves_the_model_coming_back()
    {
        await using var world = new World(holdReturns: true);
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        await world.LendAsync();

        await using var stream = await world.Fx.OpenTurnAsync(hash);
        var turn = (await stream.NextAsync())!.Str("turnId")!;
        await stream.NextAsync();
        world.Fx.Services.GetRequiredService<LocalHarness>().Cancel("kgsm", turn).Should().BeTrue();
        (await stream.ReadToEndAsync())[^1].Str("code").Should().Be("cancelled");
        await Eventually.Holds(() => world.Lender.Reclaims == 1, "the card is asked for");

        await world.Lender.GiveBack();

        await Eventually.Holds(() => world.Lending.Present, "the model is back");
    }

    [Fact]
    public async Task A_model_that_does_not_start_ends_the_turn_with_a_reason_and_the_next_turn_tries_again()
    {
        await using var world = new World();
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        await world.LendAsync();
        world.Unit.Refuses = true;

        await using (var stream = await world.Fx.OpenTurnAsync(hash))
            (await stream.ReadToEndAsync())[^1].Str("message").Should().Contain("could not get ready");

        world.Unit.Refuses = false;
        world.Fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var stream = await world.Fx.OpenTurnAsync(hash, messageId: "m2"))
            (await stream.ReadToEndAsync())[^1].Str("text").Should().Be("Hello.");
    }

    [Fact]
    public async Task A_turn_does_not_wait_for_the_card_for_ever()
    {
        await using var world = new World(holdReturns: true);
        var hash = await world.Fx.RegisterAsync(Profiles.Kgsm());
        await world.LendAsync();

        await using var stream = await world.Fx.OpenTurnAsync(hash);
        var ending = stream.ReadToEndAsync();
        await Eventually.Holds(
            () =>
            {
                world.Clock.Advance(TimeSpan.FromMinutes(2));
                return ending.IsCompleted;
            },
            "the turn has given up");

        (await ending)[^1].Str("message").Should().Contain("busy with other work");
    }

    [Fact]
    public async Task Opening_a_voice_session_brings_the_model_back()
    {
        await using var world = new World();
        await world.LendAsync();

        world.Fx.Services.GetRequiredService<VoiceSessions>()
            .Open("kgsm", Una, new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button }, []);

        await Eventually.Holds(() => world.Lending.Present, "the model is back");
    }

    [Fact]
    public async Task A_budget_given_back_unasked_loads_the_model_and_does_not_count_as_use()
    {
        await using var world = new World();
        await world.LendAsync();

        await world.Lender.GiveBack();

        world.Lending.Present.Should().BeTrue();
        (await world.Lender.YieldAsync()).Should().BeTrue("still nobody has used the assistant");
    }

    [Fact]
    public async Task A_harness_that_starts_with_the_server_stopped_says_so_to_the_broker_and_brings_it_back()
    {
        await using var world = new World(runs: false);

        world.Lender.StartedLent.Should().BeTrue();
        await Eventually.Holds(() => world.Lending.Present, "the model is back");
        world.Lender.Reclaims.Should().Be(1);
    }

    [Fact]
    public async Task A_harness_with_no_broker_brings_the_model_back_alone()
    {
        await using var world = new World();
        await world.LendAsync();
        world.Lender.Brokered = false;

        using (await world.Lending.EnterAsync())
            world.Unit.Runs.Should().BeTrue();
    }

    // ---- what happens beside a loan -----------------------------------------------------------

    [Fact]
    public async Task The_slots_are_warmed_once_after_a_return_and_not_while_the_turn_that_waited_runs()
    {
        await using var world = new World();
        await world.LendAsync();
        var quiet = 0;
        world.Lending.Quiet += () => Interlocked.Increment(ref quiet);

        var turn = await world.Lending.AttendAsync(used: true);
        Volatile.Read(ref quiet).Should().Be(0);
        world.Lending.CameBackAt.Should().NotBeNull();
        turn.Dispose();
        world.Clock.Advance(TimeSpan.FromSeconds(30));
        await Eventually.Holds(() => Volatile.Read(ref quiet) == 1, "the slots may be warmed");

        // Once per return: a turn that ends later warms nothing.
        (await world.Lending.AttendAsync(used: true)).Dispose();
        world.Clock.Advance(TimeSpan.FromSeconds(30));
        await world.LendAsync();
        await world.Lender.GiveBack();
        Volatile.Read(ref quiet).Should().Be(2, "one for each return");
    }

    [Fact]
    public async Task Background_work_leaves_a_model_that_is_away_alone()
    {
        await using var world = new World();
        var sweep = world.Fx.Services.GetServices<IHostedService>().OfType<KnowledgeSweep>().Single();
        var reading = world.Fx.Services.GetRequiredService<MemoryReadingSweep>();
        sweep.Idle.Should().BeTrue();
        await world.LendAsync();

        sweep.Idle.Should().BeFalse();
        reading.Idle.Should().BeFalse();
        world.Lending.TryEnter().Should().BeNull();
        world.Unit.Runs.Should().BeFalse();
    }

    [Fact]
    public async Task The_status_says_the_model_is_away()
    {
        await using var world = new World();
        await world.LendAsync();

        using var client = world.Fx.Client();
        (await client.GetStringAsync(HarnessRoutes.Status)).Should().Contain("\"away\":true");
    }

    [Fact]
    public async Task A_harness_that_names_no_unit_never_lends()
    {
        await using var fx = new HarnessFixture();

        fx.Services.GetRequiredService<IBackendPresence>().Should().BeOfType<AlwaysPresent>();
    }
}
