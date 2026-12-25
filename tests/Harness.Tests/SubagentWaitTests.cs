using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The reports of a conversation's sub-agents wait in its inbox until none of them works any more, or for ten minutes from the
/// first, and one turn tells them all. A message from the person ends the wait: the reports are told first, then the message.
/// The clock is the fixture's, which a test moves, and a turn starts when a test starts it.
/// </summary>
public class SubagentWaitTests
{
    private const string Una = "user-1";
    private const string Still = "Still working, and not in what follows: ";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static LocalHarness Harness(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>();

    private static TurnManager Turns(HarnessFixture fx) => fx.Services.GetRequiredService<TurnManager>();

    // A turn of c1 whose model starts these sub-agents and ends; answers their ids in order.
    private static async Task<IReadOnlyList<string>> SpawnAsync(HarnessFixture fx, string hash, params string[] descriptions)
    {
        fx.Scheduler.Enqueue(Spawning(descriptions), Steps.Say("Launched."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "check everything");
        return [.. (await stream.ReadToEndAsync()).Where(f => f.Type == FrameTypes.ToolSuccess)
            .Select(f => f.Data.GetProperty("card").GetProperty("id").GetString()!)];
    }

    private static ModelStep Spawning(params string[] descriptions) =>
        Steps.Call([.. descriptions.Select(d => (SubagentTools.Name, $$"""{"description":"{{d}}","prompt":"Check {{d}}"}"""))]);

    private static async Task<IReadOnlyList<QueuedWork>> DueAsync(HarnessFixture fx, string conversation = "c1") =>
        [.. (await Harness(fx).WorkAsync("kgsm")).Queued.Where(q => q.ConversationId == conversation)];

    private static async Task<SseStream> StartAsync(HarnessFixture fx, string hash, QueuedWork work) =>
        await fx.OpenTurnAsync(
            hash, messageId: work.MessageId, prompt: "", conversation: work.ConversationId, shape: r => r.InputId = work.InputId);

    // A sub-agent's turn, run to its answer, and its report in the parent's inbox with everything that follows its end done.
    private static async Task ReportsAsync(HarnessFixture fx, string hash, string childId, string answer)
    {
        var held = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Count;
        fx.Scheduler.Enqueue(Steps.Say(answer));
        await using (var stream = await StartAsync(fx, hash, (await DueAsync(fx, childId)).Single()))
            await stream.ReadToEndAsync();
        await Eventually.Holds(
            async () => Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Count == held + 1
                        && (await Subagents(fx).AtWorkAsync("kgsm", "user-1:c1", new HashSet<string>(), CancellationToken.None))
                        .All(s => !s.ChildKey.EndsWith(childId, StringComparison.Ordinal)),
            "the sub-agent has reported");
    }

    private static SubagentBook Subagents(HarnessFixture fx) => fx.Services.GetRequiredService<SubagentBook>();

    private static async Task<IReadOnlyList<HistoryTurn>> TurnsAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory))!;
        return [.. history.Entries.Where(e => e.Turn is not null).Select(e => e.Turn!)];
    }

    private static string Asked(HarnessFixture fx) => fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;

    private static void Hold(HarnessFixture fx, string hash, string id, string kind, bool attended, string conversation = "c1") =>
        Turns(fx).HoldInput(
            "kgsm", Una, "Una", "UTC", conversation, "report_" + id, $"<background-result {id}>",
            new InputSource { Kind = kind, Title = id, Attended = attended, Reports = [new SourceReport { Id = id, Title = id, Text = "done" }] },
            hash, joinsRun: false);

    // ---- one answer, when all are in ------------------------------------------------------------

    [Fact]
    public async Task Three_reports_are_one_turn_after_the_last()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods", "Updates");

        await ReportsAsync(fx, hash, children[1], "Two mods are old.");
        (await DueAsync(fx)).Should().BeEmpty("two still work");
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        (await DueAsync(fx)).Should().BeEmpty("one still works");
        await ReportsAsync(fx, hash, children[2], "One update waits.");

        var work = (await DueAsync(fx)).Should().ContainSingle().Subject;
        work.Source!.Title.Should().Be("Mods, Backups, Updates");
        work.Source.Reports!.Select(r => (r.Id, r.Text)).Should().Equal(
            (children[1], "Two mods are old."), (children[0], "All backed up."), (children[2], "One update waits."));

        fx.Scheduler.Enqueue(Steps.Say("Here is all of it."));
        await using (var stream = await StartAsync(fx, hash, work))
        {
            var admitted = (await stream.ReadToEndAsync())[0];
            admitted.Data.GetProperty("source").GetProperty("reports").GetArrayLength().Should().Be(3);
        }

        var read = Asked(fx);
        read.Should().StartWith("<background-result kind=\"subagent\"").And.NotContain(Still);
        int[] at = [read.IndexOf("Two mods are old.", StringComparison.Ordinal), read.IndexOf("All backed up.", StringComparison.Ordinal), read.IndexOf("One update waits.", StringComparison.Ordinal)];
        at.Should().BeInAscendingOrder().And.NotContain(-1);
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
        (await DueAsync(fx)).Should().BeEmpty();
        (await TurnsAsync(fx)).Last().Source!.Reports.Should().HaveCount(3);
    }

    [Fact]
    public async Task Ten_minutes_after_the_first_report_one_turn_tells_what_is_in_and_names_who_still_works()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods", "Updates");
        var first = fx.Clock.GetUtcNow();
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        fx.Clock.Advance(TimeSpan.FromMinutes(4));
        await ReportsAsync(fx, hash, children[1], "Two mods are old.");

        (await Harness(fx).NextWorkAsync()).Should().Be(first.AddMinutes(10), "the wait is the first report's");
        fx.Clock.Advance(TimeSpan.FromMinutes(6) - TimeSpan.FromSeconds(1));
        (await DueAsync(fx)).Should().BeEmpty();
        fx.Clock.Advance(TimeSpan.FromSeconds(1));

        var work = (await DueAsync(fx)).Should().ContainSingle().Subject;
        work.Source!.Reports.Should().HaveCount(2);
        fx.Scheduler.Enqueue(Steps.Say("So far."));
        await using (var stream = await StartAsync(fx, hash, work))
            await stream.ReadToEndAsync();
        Asked(fx).Should().StartWith(Still + "Updates.").And.Contain("All backed up.").And.Contain("Two mods are old.");

        await ReportsAsync(fx, hash, children[2], "One update waits.");
        (await DueAsync(fx)).Should().ContainSingle().Which.Source!.Reports.Should().ContainSingle();
    }

    [Fact]
    public async Task A_sub_agent_that_waits_for_the_persons_permission_works()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria-1"}""")));
        await using var asking = await StartAsync(fx, hash, (await DueAsync(fx, children[1])).Single());
        var called = (await asking.UntilAsync(FrameTypes.ToolCalled)).Found;
        var turnId = Turns(fx).OpenTurns("kgsm").Single().Id;
        _ = fx.AskAsync(turnId, called.Str("callId")!, new PermissionAskPost { Permission = "status", Title = "Read it?" });
        await asking.UntilAsync(FrameTypes.PermissionAsked);

        await ReportsAsync(fx, hash, children[0], "All backed up.");

        (await Subagents(fx).InfosAsync("kgsm", "user-1:c1", CancellationToken.None)).Single(i => i.Id == children[1]).State
            .Should().Be(SubagentStates.Waiting);
        (await DueAsync(fx)).Should().BeEmpty();
        fx.Clock.Advance(TimeSpan.FromMinutes(10));
        (await DueAsync(fx)).Should().ContainSingle("an ask nobody answers holds the others no longer than that");
    }

    [Fact]
    public async Task A_report_that_came_after_the_sub_agents_were_looked_at_waits_for_the_next_look()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        var none = new HashSet<string>();

        Turns(fx).Due("kgsm", none, idle: none).Should().BeEmpty("nobody looked at who works in its conversation");
        Turns(fx).Due("kgsm", none, idle: new HashSet<string> { "user-1:c1" }).Should().ContainSingle();
    }

    [Fact]
    public async Task Reports_that_wait_hold_up_nothing_behind_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        await ReportsAsync(fx, hash, children[0], "All backed up.");

        Hold(fx, hash, "sh_1", InputSources.Shell, attended: true);

        (await DueAsync(fx)).Should().ContainSingle().Which.Source!.Kind.Should().Be(InputSources.Shell);
    }

    [Fact]
    public async Task Reports_are_told_together_only_with_those_as_attended_as_they_are()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        Hold(fx, hash, "b", InputSources.SubagentReport, attended: false);
        Hold(fx, hash, "c", InputSources.SubagentReport, attended: true);

        var first = (await DueAsync(fx)).Should().ContainSingle().Subject;
        first.Source!.Reports!.Select(r => r.Id).Should().Equal("a", "c");
        await using (var stream = await StartAsync(fx, hash, first))
            (await stream.ReadToEndAsync())[0].Data.TryGetProperty("unattended", out _).Should().BeFalse();

        var second = (await DueAsync(fx)).Should().ContainSingle().Subject;
        second.Source!.Reports!.Select(r => r.Id).Should().Equal("b");
        await using (var stream = await StartAsync(fx, hash, second))
            (await stream.ReadToEndAsync())[0].Data.GetProperty("unattended").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Ends_of_background_commands_are_told_together_and_wait_for_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpawnAsync(fx, hash, "Backups");
        Hold(fx, hash, "sh_1", InputSources.Shell, attended: true);
        Hold(fx, hash, "sh_2", InputSources.Shell, attended: true);

        var work = (await DueAsync(fx)).Should().ContainSingle().Subject;

        (work.Source!.Kind, work.Source.Title).Should().Be((InputSources.Shell, "sh_1, sh_2"));
        await using (var stream = await StartAsync(fx, hash, work))
            await stream.ReadToEndAsync();
        Asked(fx).Should().StartWith("<background-result sh_1>\n\n<background-result sh_2>");
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_the_task_of_the_last_sub_agent_at_work_ends_the_wait()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        await Harness(fx).NextSignalsAsync(TimeSpan.Zero);

        var task = Harness(fx).InboxOf("kgsm", Una, children[1]).Inputs.Single();
        Harness(fx).CancelInput("kgsm", Una, children[1], task.InputId).Should().BeTrue();

        (await DueAsync(fx)).Should().ContainSingle();
        (await Harness(fx).NextSignalsAsync(TimeSpan.Zero)).Should().Contain(s => s.Type == SignalTypes.WorkChanged);
    }

    // ---- a message from the person --------------------------------------------------------------

    [Fact]
    public async Task A_message_to_an_idle_conversation_ends_the_wait_and_is_answered_after_the_reports()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "The backups are done."));

        Frame held;
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "any news?"))
            held = (await stream.ReadToEndAsync()).Should().ContainSingle("the message is held, and its answer is that alone").Subject;

        held.Type.Should().Be(FrameTypes.InputHeld);
        held.Str("delivery").Should().Be(InputDeliveries.Queue);
        var telling = Turns(fx).Find("kgsm", held.Str("turnId")!)!;
        telling.Source!.Reports.Should().ContainSingle();
        await fx.Scheduler.WaitForRequestsAsync(4);
        Asked(fx).Should().StartWith(Still + "Mods.");
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Which.Text.Should().Be("any news?");

        gate.SetResult();
        await Eventually.Holds(async () => (await DueAsync(fx)).Count == 1, "the message's turn is due");
        fx.Scheduler.Enqueue(Steps.Say("Only that so far."));
        await using (var stream = await StartAsync(fx, hash, (await DueAsync(fx)).Single()))
            await stream.ReadToEndAsync();

        (await TurnsAsync(fx)).Select(t => t.Final).Should().Equal("Launched.", "The backups are done.", "Only that so far.");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains("The backups are done."), "it is answered by one who has read them");
    }

    [Fact]
    public async Task A_message_that_waited_out_the_running_turn_comes_after_the_reports_that_came_meanwhile()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Spawning("Backups", "Mods"), Steps.SayAfter(gate.Task, "Launched."));
        await using var parent = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "check everything");
        await parent.UntilAsync(FrameTypes.ToolSuccess);
        await fx.Scheduler.WaitForRequestsAsync(2);
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "any news?"))
            await stream.ReadToEndAsync();
        var children = (await Subagents(fx).InfosAsync("kgsm", "user-1:c1", CancellationToken.None)).Select(i => i.Id).ToList();
        await ReportsAsync(fx, hash, children[0], "All backed up.");

        gate.SetResult();
        await parent.ReadToEndAsync();
        await Eventually.Holds(async () => (await DueAsync(fx)).Count == 1, "the parent's turn has ended");

        var first = (await DueAsync(fx)).Single();
        first.Source!.Kind.Should().Be(InputSources.SubagentReport, "one of the two still works, and the message ends the wait");
        await using (var stream = await StartAsync(fx, hash, first))
            await stream.ReadToEndAsync();
        await Eventually.Holds(async () => (await DueAsync(fx)).Count == 1, "the reports' turn has ended");
        (await DueAsync(fx)).Single().MessageId.Should().Be("m2");
    }

    [Fact]
    public async Task A_steered_message_to_an_idle_conversation_goes_into_the_turn_that_tells_the_reports()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "The backups are done."), Steps.Say("Only that so far."));

        Frame held;
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "any news?", shape: r =>
            {
                r.Delivery = InputDeliveries.Steer;
                r.Speak = true;
            }))
            held = (await stream.ReadToEndAsync()).Single();
        held.Str("delivery").Should().Be(InputDeliveries.Steer);
        var telling = Turns(fx).Find("kgsm", held.Str("turnId")!)!;
        gate.SetResult();
        await using (var stream = await fx.ReattachAsync(telling.Id))
        {
            var frames = await stream.ReadToEndAsync();
            frames.Should().ContainSingle(f => f.Type == FrameTypes.InputDelivered);
            frames[^1].Type.Should().Be(FrameTypes.TurnFinal);
        }

        telling.Request.Speak.Should().BeTrue("the message was to be answered aloud, and this turn answers it");
        (await TurnsAsync(fx)).Should().HaveCount(2, "the reports and the message are one turn");
        (await DueAsync(fx)).Should().BeEmpty();
    }

    [Fact]
    public async Task Answers_to_a_question_go_at_once_and_the_reports_wait_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(fx, hash, "Backups", "Mods");
        await ReportsAsync(fx, hash, children[0], "All backed up.");
        fx.Scheduler.Enqueue(Steps.Say("Valheim it is."));

        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", shape: r =>
                         r.Answers = [new QuestionAnswer { Header = "Game", Question = "Which?", Text = "Valheim" }]))
            (await stream.ReadToEndAsync())[0].Type.Should().Be(FrameTypes.TurnAdmitted);

        await Eventually.Holds(async () => (await Harness(fx).WorkAsync("kgsm")).Running.Count == 0, "the answer's turn has ended");
        (await DueAsync(fx)).Should().BeEmpty();
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle();
    }

    [Fact]
    public async Task Reports_take_none_of_the_room_of_what_the_person_sends()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Done."));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1");
        await fx.Scheduler.WaitForRequestsAsync(1);
        for (var i = 0; i < SubagentTools.MaxRunning; i++)
            Hold(fx, hash, $"r{i}", InputSources.SubagentReport, attended: true);

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and the mods?");

        (await stream.ReadToEndAsync()).Should().ContainSingle().Which.Type.Should().Be(FrameTypes.InputHeld);
        gate.SetResult();
    }

    // ---- nothing lost, nothing told twice -------------------------------------------------------

    [Fact]
    public async Task Reports_that_wait_outlast_a_restart_and_are_told_once()
    {
        await using var before = new HarnessFixture();
        var hash = await before.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(before, hash, "Backups", "Mods", "Updates");
        await ReportsAsync(before, hash, children[0], "All backed up.");
        await ReportsAsync(before, hash, children[1], "Two mods are old.");

        // The harness again over what the first one left, with nothing in memory.
        await using var after = new HarnessFixture(
            new Dictionary<string, string?> { ["Conversation:DatabasePath"] = Path.Combine(before.Root, "state.db") });
        await after.RegisterAsync(Profiles.Kgsm());
        (await DueAsync(after)).Should().BeEmpty("one still has its task waiting");
        (await Harness(after).NextWorkAsync()).Should().Be(after.Clock.GetUtcNow().AddMinutes(10));
        await ReportsAsync(after, hash, children[2], "One update waits.");

        var work = (await DueAsync(after)).Should().ContainSingle().Subject;
        await using (var stream = await StartAsync(after, hash, work))
            await stream.ReadToEndAsync();

        work.Source!.Reports!.Select(r => r.Text).Should().Equal("All backed up.", "Two mods are old.", "One update waits.");
        (await DueAsync(after)).Should().BeEmpty();
        await using var again = new HarnessFixture(
            new Dictionary<string, string?> { ["Conversation:DatabasePath"] = Path.Combine(before.Root, "state.db") });
        await again.RegisterAsync(Profiles.Kgsm());
        (await Harness(again).WorkAsync("kgsm")).Queued.Should().BeEmpty();
        (await TurnsAsync(again)).Where(t => t.Source is not null).Should().ContainSingle();
    }

    [Fact]
    public async Task A_sub_agent_a_restart_cut_off_works_until_its_turn_is_resumed_and_ends()
    {
        await using var before = new HarnessFixture();
        var hash = await before.RegisterAsync(Profiles.Kgsm());
        var children = await SpawnAsync(before, hash, "Backups", "Mods");
        await ReportsAsync(before, hash, children[0], "All backed up.");
        before.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria-1"}""")));
        await using (var cut = await StartAsync(before, hash, (await DueAsync(before, children[1])).Single()))
        {
            await cut.UntilAsync(FrameTypes.ToolCalled);

            await using var after = new HarnessFixture(
                new Dictionary<string, string?> { ["Conversation:DatabasePath"] = Path.Combine(before.Root, "state.db") });
            await after.RegisterAsync(Profiles.Kgsm());

            var work = await Harness(after).WorkAsync("kgsm");
            work.Unfinished.Should().ContainSingle().Which.ConversationId.Should().Be(children[1]);
            work.Queued.Should().BeEmpty("the report waits for the one to resume");

            await using (var resumed = await after.OpenTurnAsync(hash, "resume", "", children[1], shape: r => r.Resume = true))
                await resumed.ReadToEndAsync();
            await Eventually.Holds(async () => (await DueAsync(after)).Count == 1, "both are in");
            (await DueAsync(after)).Single().Source!.Reports.Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task A_start_of_reports_already_told_is_answered_with_the_turn_that_told_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        Hold(fx, hash, "b", InputSources.SubagentReport, attended: true);
        var rows = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs;
        var work = (await DueAsync(fx)).Single();
        await using (var stream = await StartAsync(fx, hash, work))
            await stream.ReadToEndAsync();
        var told = Turns(fx).FindByMessage("kgsm", Una, work.MessageId)!;

        foreach (var row in rows)
        {
            var again = await Harness(fx).StartTurnAsync(
                "kgsm",
                new TurnRequest
                {
                    MessageId = row.MessageId, ProfileHash = hash, ConversationId = "c1", InputId = row.InputId,
                    Person = new TurnPerson { Subject = Una, DisplayName = "Una" },
                },
                CancellationToken.None);
            again.Value!.TurnId.Should().Be(told.Id);
        }

        fx.Scheduler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task An_input_that_changed_as_its_turn_started_is_told_as_it_stands()
    {
        Action? meanwhile = null;
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<IConversationStore>();
            builder.Services.AddSingleton<IConversationStore>(services => StoreTap.Over(
                services.GetRequiredService<SqliteConversationStore>(), method =>
                {
                    // Read between the inbox and the turn, to say who still works.
                    if (method == nameof(IConversationStore.ListUnfinishedAsync))
                        Interlocked.Exchange(ref meanwhile, null)?.Invoke();
                }));
        });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        Hold(fx, hash, "b", InputSources.SubagentReport, attended: true);
        var work = (await DueAsync(fx)).Single();
        var inbox = fx.Services.GetRequiredService<InboxStore>();
        var second = inbox.All("kgsm")[1];
        meanwhile = () => inbox.Rewrite("kgsm", second.Id, "<background-result b, and more>", second.Request, second.Source!).Should().BeTrue();

        await using (var stream = await StartAsync(fx, hash, work))
            (await stream.ReadToEndAsync())[0].Data.GetProperty("source").GetProperty("reports").GetArrayLength().Should().Be(2);

        meanwhile.Should().BeNull();
        Asked(fx).Should().Contain("<background-result a>").And.Contain("<background-result b, and more>");
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_held_report_is_neither_sent_now_nor_withdrawn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Seven players."));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "who is on?");
        await fx.Scheduler.WaitForRequestsAsync(1);
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        var held = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Single();
        using var client = fx.Client();
        var address = $"/people/{Una}/conversations/c1/inbox/{held.InputId}";

        (await client.PatchAsync(address, JsonContent.Create(new InboxDeliveryPatch { Delivery = InputDeliveries.Steer }, Json.InboxDeliveryPatch)))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        (await client.DeleteAsync(address)).StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);

        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Which.Should().BeEquivalentTo(held);
        gate.SetResult();
        (await running.ReadToEndAsync()).Should().NotContain(f => f.Type == FrameTypes.InputDelivered);
        await Harness(fx).TurnsIdleAsync();
        (await DueAsync(fx)).Should().ContainSingle().Which.InputId.Should().Be(held.InputId);
    }

    /// <summary>The store, saying the name of each call before it is made.</summary>
    public class StoreTap : System.Reflection.DispatchProxy
    {
        private IConversationStore _store = null!;
        private Action<string> _called = null!;

        internal static IConversationStore Over(IConversationStore store, Action<string> called)
        {
            var proxy = Create<IConversationStore, StoreTap>();
            ((StoreTap)(object)proxy)._store = store;
            ((StoreTap)(object)proxy)._called = called;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            _called(method!.Name);
            return method.Invoke(_store, args);
        }
    }

    [Fact]
    public async Task A_turn_that_cannot_take_every_input_takes_none()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Hold(fx, hash, "a", InputSources.SubagentReport, attended: true);
        Hold(fx, hash, "b", InputSources.SubagentReport, attended: true);
        var inbox = fx.Services.GetRequiredService<InboxStore>();
        var rows = inbox.All("kgsm");
        inbox.Remove("kgsm", rows[1].Id);

        inbox.Take("kgsm", rows).Should().BeFalse();

        inbox.All("kgsm").Should().ContainSingle().Which.Id.Should().Be(rows[0].Id);
    }

    // ---- the end of the ten minutes reaches who starts work --------------------------------------

    [Fact]
    public async Task The_hosts_driver_looks_when_the_wait_ends_and_not_an_interval_later()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero));
        await using var world = new McpWorld(
            harnessServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            },
            settings: new Dictionary<string, string?> { ["Assistant:Background"] = "true", ["Assistant:WorkInterval"] = "06:00:00" });
        var hash = await world.ReadyAsync();
        var fx = world.Harness;
        // The driver starts both sub-agents beside their parent's turn: one answers and the other never does.
        ModelStep answer = (request, ct) =>
            (request.Messages.Any(m => m.Content.Contains("Check Mods", StringComparison.Ordinal)) ? Steps.Hang() : Steps.Say("All in order."))(request, ct);
        fx.Scheduler.Enqueue(Spawning("Backups", "Mods"), answer, answer, answer);
        await using (var stream = await world.OpenTurnAsync(hash, prompt: "check everything"))
            await stream.ReadToEndAsync();
        await Eventually.Holds(() => Harness(fx).InboxOf("sample", Una, "c1").Inputs.Count == 1, "one has reported");
        await fx.Scheduler.WaitForRequestsAsync(4);
        fx.Scheduler.Requests.Should().HaveCount(4, "the report waits for the other");

        clock.Advance(TimeSpan.FromMinutes(10));

        await fx.Scheduler.WaitForRequestsAsync(5);
        Asked(fx).Should().StartWith(Still).And.Contain("All in order.");
    }
}
