using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// The work a plugin picks up at the harness when it registers there: a running turn it holds no reader of, read
/// again to run its tools, and a conversation the harness left unfinished, resumed.
/// </summary>
public class WorkPickupTests
{
    /// <summary>Credentials that hold nobody: work no request carries cannot act for anyone.</summary>
    private sealed class HoldingNobody : IPersonCredentials
    {
        public void Started(PluginPerson person)
        {
        }

        public ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken) => ValueTask.FromResult(person);

        public ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken) =>
            ValueTask.FromResult<PluginPerson?>(null);
    }

    // Holds a session for everyone, as the notes plugin's own principal.
    private sealed class HoldingEveryone : IPersonCredentials
    {
        public void Started(PluginPerson person)
        {
        }

        public ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken) => ValueTask.FromResult(person);

        public ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken) =>
            ValueTask.FromResult<PluginPerson?>(new PluginPerson(subject, displayName, new Notes.NotesPrincipal(true)));
    }

    private static WorkPickup PickupOf(PluginFixture fx) =>
        fx.PluginServices.GetServices<IHostedService>().OfType<WorkPickup>().Single();

    /// <summary>A turn opened at the harness under the plugin's profile that no process of the plugin reads, as one a restart left.</summary>
    private static async Task<(HarnessFrameStream Stream, string TurnId)> OrphanAsync(PluginFixture fx, string conversation)
    {
        await fx.WaitForRegistrationAsync();
        var stream = await fx.Harness.OpenTurnAsync(new TurnRequest
        {
            MessageId = "m-" + conversation,
            ProfileHash = fx.Registration.Hash!,
            ConversationId = conversation,
            Person = new TurnPerson { Subject = "u1", DisplayName = "Una" },
            Prompt = "note: buy milk",
        });
        string? turnId = null;
        await Eventually.Holds(async () =>
        {
            var work = await fx.Harness.WorkAsync();
            turnId = work.Running.SingleOrDefault(t => t.ConversationId == conversation)?.TurnId;
            return turnId is not null;
        }, "the harness lists the turn");
        return (stream, turnId!);
    }

    /// <summary>The fixture's extra tools, the one under test recording who it ran as.</summary>
    private static Action<IServiceCollection> RecordingWho(List<string> ranAs) => services =>
    {
        foreach (var name in new[] { "explode", "slow", "guarded" })
            services.AddSingleton<IPluginTool>(new TestTool(name, (_, _) => ValueTask.FromResult(PluginToolResult.Ok("unused"))));
        services.AddSingleton<IPluginTool>(new TestTool("import_notes", (_, context) =>
        {
            lock (ranAs)
                ranAs.Add(context.Person.Subject);
            return ValueTask.FromResult(PluginToolResult.Ok("Imported 3 notes."));
        }));
    };

    [Fact]
    public async Task A_running_turn_no_process_reads_is_read_again_and_its_tools_run_as_its_person()
    {
        var ranAs = new List<string>();
        await using var fx = await new PluginFixture(extraTools: true, services: RecordingWho(ranAs)).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("import_notes", "{}")), Steps.Say("Imported."));
        var (stream, turnId) = await OrphanAsync(fx, "c-adopt");
        await using (stream)
        {
            await PickupOf(fx).PickUpAsync(CancellationToken.None);

            await Eventually.Holds(async () => (await fx.Harness.WorkAsync()).Running.All(t => t.TurnId != turnId), "the turn ends");
        }

        lock (ranAs)
            ranAs.Should().Equal("u1");
        fx.PluginServices.GetRequiredService<PluginTurns>().Holds(turnId).Should().BeTrue();
    }

    [Fact]
    public async Task A_turn_whose_person_is_not_held_answers_its_calls_as_failures_the_model_reads()
    {
        await using var fx = await new PluginFixture(services: services =>
        {
            services.RemoveAll<IPersonCredentials>();
            services.AddSingleton<IPersonCredentials, HoldingNobody>();
        }).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"buy milk"}""")), Steps.Say("I could not."));
        var (stream, _) = await OrphanAsync(fx, "c-unheld");
        await using (stream)
        {
            await PickupOf(fx).PickUpAsync(CancellationToken.None);
            await Eventually.Holds(() => fx.Scheduler.Requests.Count >= 2, "the model reads the call's answer");
        }

        fx.Notes.Of("u1").Should().BeEmpty();
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains("cannot act for Una", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_conversation_the_harness_left_unfinished_is_resumed_as_its_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"buy milk"}""")));
        var (stream, turnId) = await OrphanAsync(fx, "c-resume");
        await using (stream)
        {
            await Eventually.Holds(async () => (await fx.Harness.PendingAsync(turnId)).Calls.Count == 1, "the turn waits on its call");

            // The harness stops the turn as it does when it shuts down: the call has no result, the turn no end.
            fx.HarnessServices.GetRequiredService<TheKrystalShip.Harness.LocalHarness>().Find("notes", turnId)!.CancelAbandoned();
            await Eventually.Holds(async () => (await fx.Harness.WorkAsync()).Unfinished.Any(u => u.ConversationId == "c-resume"),
                "the harness lists the conversation as unfinished");
        }

        fx.Scheduler.Enqueue(Steps.Say("Picked it up again."));
        await PickupOf(fx).PickUpAsync(CancellationToken.None);

        await Eventually.Holds(async () => (await fx.Harness.WorkAsync()) is { Running.Count: 0, Unfinished.Count: 0 },
            "the resumed turn ends and nothing is left unfinished");
        var history = await fx.Browser().GetStringAsync("/assistant/conversations/c-resume");
        history.Should().Contain("Picked it up again.").And.NotContain("\"unfinished\"");
    }

    [Fact]
    public async Task A_schedules_wake_runs_its_check_as_its_person_and_starts_an_unattended_turn_only_when_it_matches()
    {
        await using var fx = await new PluginFixture(services: services =>
        {
            services.RemoveAll<IPersonCredentials>();
            services.AddSingleton<IPersonCredentials, HoldingEveryone>();
        }).StartAsync();
        await fx.WaitForRegistrationAsync();
        fx.Scheduler.Enqueue(
            Steps.Call(("schedule_create", """{"title":"Milk","prompt":"Remind me about milk","every":"15m","if":{"tool":"list_notes","matches":"milk","says":"milk is on the list"}}""")),
            Steps.Say("Scheduled."));
        await using (var made = await fx.Harness.OpenTurnAsync(new TurnRequest
        {
            MessageId = "m-schedule", ProfileHash = fx.Registration.Hash!, ConversationId = "c-wake",
            Person = new TurnPerson { Subject = "u1", DisplayName = "Una" }, Prompt = "every 15 minutes, remind me if milk is listed",
        }))
            await foreach (var _ in made.ReadAsync())
            {
            }
        var book = fx.HarnessServices.GetRequiredService<TheKrystalShip.Harness.Schedules.ScheduleBook>();
        var clock = fx.HarnessServices.GetRequiredService<TimeProvider>();

        await book.FireDueAsync(clock.GetUtcNow().AddMinutes(16), CancellationToken.None);
        await PickupOf(fx).PickUpAsync(CancellationToken.None);
        (await fx.Harness.WorkAsync()).Queued.Should().BeEmpty("a check that did not match leaves nothing to start");
        fx.Scheduler.Requests.Should().HaveCount(2, "the model was not woken");

        fx.Notes.Add("u1", "buy milk");
        fx.Scheduler.Enqueue(Steps.Say("Milk is still on your list."));
        await book.FireDueAsync(clock.GetUtcNow().AddMinutes(31), CancellationToken.None);
        await PickupOf(fx).PickUpAsync(CancellationToken.None);

        await Eventually.Holds(() => fx.Scheduler.Requests.Count == 3, "the wake's turn asks the model");
        await Eventually.Holds(async () => (await fx.Harness.WorkAsync()).Running.Count == 0, "the wake's turn ends");
        var history = await fx.Browser().GetStringAsync("/assistant/conversations/c-wake");
        history.Should().Contain("Milk is still on your list.").And.Contain("\"unattended\":true");
    }
}
