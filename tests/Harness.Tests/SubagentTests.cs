using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A conversation's sub-agents (decision 0146): <c>subagent</c> returns at once and the child is a conversation of its own
/// whose task waits in its inbox; each time the child goes idle its parent's inbox gains a report holding its whole last
/// answer; a child starts no children; at most ten run at once; stopping the parent's turn stops them.
/// </summary>
public class SubagentTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Profile() => Profiles.Kgsm(Profiles.Tool("get_status"));

    private static string Spawn(string description = "Backups", string prompt = "Check every backup", string? session = null) =>
        $$"""{"description":"{{description}}","prompt":"{{prompt}}"{{(session is null ? "" : $",\"sessionID\":\"{session}\"")}}}""";

    private static LocalHarness Harness(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>();

    // A parent turn whose model starts sub-agents with these arguments, read to its end.
    private static async Task<IReadOnlyList<Frame>> ParentAsync(HarnessFixture fx, string hash, params string[] spawns)
    {
        fx.Scheduler.Enqueue(Steps.Call([.. spawns.Select(s => (SubagentTools.Name, s))]), Steps.Say("Launched."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "p" + Guid.NewGuid().ToString("N"), prompt: "check the backups");
        return await stream.ReadToEndAsync();
    }

    // The child's task waits in its inbox; the plugin starts its turn, which this does.
    private static async Task<IReadOnlyList<Frame>> RunChildAsync(HarnessFixture fx, string hash, string childId)
    {
        var task = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == childId);
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: task.MessageId, prompt: "", conversation: childId, shape: r => r.InputId = task.InputId);
        return await stream.ReadToEndAsync();
    }

    private static async Task<IReadOnlyList<SubagentInfo>> ChildrenAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, conversation), Json.ConversationHistory))!.Subagents;
    }

    [Fact]
    public async Task A_spawn_returns_at_once_with_the_child_whose_task_waits_in_its_inbox()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());

        var frames = await ParentAsync(fx, hash, Spawn());

        var started = frames.Single(f => f.Type == FrameTypes.ToolSuccess);
        var card = started.Data.GetProperty("card");
        var childId = card.GetProperty("id").GetString()!;
        (card.GetProperty("parentId").GetString(), card.GetProperty("state").GetString()).Should().Be(("c1", "working"));
        started.Str("text").Should().Contain($"sessionID: {childId}").And.Contain("DO NOT sleep");

        var task = (await Harness(fx).WorkAsync("kgsm")).Queued.Should().ContainSingle().Subject;
        (task.ConversationId, task.Source!.Kind, task.Source.Id).Should().Be((childId, InputSources.Subagent, "c1"));
        var held = Harness(fx).InboxOf("kgsm", Una, childId).Inputs.Should().ContainSingle().Subject;
        held.Text.Should().Be("You are a subagent spawned by another session.\nCheck every backup");
        (await ChildrenAsync(fx)).Should().ContainSingle().Which.State.Should().Be(SubagentStates.Working);
    }

    [Fact]
    public async Task A_child_that_goes_idle_reports_its_whole_last_answer_to_its_parents_inbox()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var childId = (await ParentAsync(fx, hash, Spawn())).Single(f => f.Type == FrameTypes.ToolSuccess).Data
            .GetProperty("card").GetProperty("id").GetString()!;
        var answer = string.Join(' ', Enumerable.Range(0, 1500).Select(i => $"line{i}"));

        fx.Scheduler.Enqueue(Steps.Say(answer));
        await RunChildAsync(fx, hash, childId);

        await Eventually.Holds(() => Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Count == 1, "the report is held");
        var report = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Single();
        report.Text.Should().StartWith($"<background-result kind=\"subagent\" sessionID=\"{childId}\" state=\"completed\" description=\"Backups\">")
            .And.Contain(answer).And.EndWith("</background-result>");
        (report.Source!.Kind, report.Source.Title, report.Delivery).Should().Be((InputSources.SubagentReport, "Backups", InputDeliveries.Queue));
        report.Source.Reports.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new SourceReport { Id = childId, Title = "Backups", State = SubagentStates.Reported, Text = answer });
        (await Harness(fx).WorkAsync("kgsm")).Queued.Should().Contain(q => q.ConversationId == "c1");
        var child = (await ChildrenAsync(fx)).Single();
        (child.State, child.ReportedAt).Should().Match<(string, DateTimeOffset?)>(x => x.Item1 == SubagentStates.Reported && x.Item2 != null);
    }

    [Fact]
    public async Task The_parents_report_turn_keeps_the_childs_answer_on_its_source_in_history()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var childId = (await ParentAsync(fx, hash, Spawn())).Single(f => f.Type == FrameTypes.ToolSuccess).Data
            .GetProperty("card").GetProperty("id").GetString()!;
        fx.Scheduler.Enqueue(Steps.Say("Two servers have no backup."));
        await RunChildAsync(fx, hash, childId);
        await Eventually.Holds(() => Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Count == 1, "the report is held");

        var report = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == "c1");
        fx.Scheduler.Enqueue(Steps.Say("Noted."));
        await using (var stream = await fx.OpenTurnAsync(
            hash, messageId: report.MessageId, prompt: "", conversation: "c1", shape: r => r.InputId = report.InputId))
            await stream.ReadToEndAsync();

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory))!;
        var source = history.Entries.Select(e => e.Turn?.Source).Last(x => x is not null)!;
        source.Kind.Should().Be(InputSources.SubagentReport);
        source.Reports.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new SourceReport { Id = childId, Title = "Backups", State = SubagentStates.Reported, Text = "Two servers have no backup." });
    }

    [Fact]
    public async Task A_follow_up_goes_to_a_child_of_this_conversation_and_an_unknown_session_id_starts_a_new_child()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var childId = (await ParentAsync(fx, hash, Spawn())).Single(f => f.Type == FrameTypes.ToolSuccess).Data
            .GetProperty("card").GetProperty("id").GetString()!;

        var frames = await ParentAsync(fx, hash, Spawn(session: "c9"), Spawn(prompt: "Also jessie", session: childId));

        frames.Should().NotContain(f => f.Type == FrameTypes.ToolFailed);
        var started = frames.Where(f => f.Type == FrameTypes.ToolSuccess).Select(f => f.Data.GetProperty("card")).ToList();
        started[0].GetProperty("id").GetString().Should().NotBe("c9").And.NotBe(childId);
        started[0].TryGetProperty("asked", out _).Should().BeFalse("the unknown id started a task, it did not continue one");
        started[1].GetProperty("asked").GetString().Should().Be("Also jessie");
        (await ChildrenAsync(fx)).Should().HaveCount(2, "the unknown id made one child, the follow-up made none");
        Harness(fx).InboxOf("kgsm", Una, childId).Inputs.Select(i => i.Text).Should().Contain("Also jessie");
    }

    [Fact]
    public async Task The_eleventh_child_running_at_once_is_refused_saying_so()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());

        var frames = await ParentAsync(fx, hash, [.. Enumerable.Range(0, SubagentTools.MaxRunning + 1).Select(i => Spawn($"Task {i}"))]);

        frames.Count(f => f.Type == FrameTypes.ToolSuccess).Should().Be(SubagentTools.MaxRunning);
        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("10 are already running");
        (await ChildrenAsync(fx)).Should().HaveCount(SubagentTools.MaxRunning);
    }

    [Theory]
    [InlineData("subagent", """{"description":"Deeper","prompt":"x"}""", "depth limit")]
    [InlineData("remember", """{"text":"Ketchup is a test server"}""", "cannot write memory")]
    [InlineData("question", """{"questions":[{"question":"Which?"}]}""", "cannot ask the person")]
    public async Task A_child_may_not_start_children_write_memory_or_questions(string tool, string arguments, string because)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var childId = (await ParentAsync(fx, hash, Spawn())).Single(f => f.Type == FrameTypes.ToolSuccess).Data
            .GetProperty("card").GetProperty("id").GetString()!;

        fx.Scheduler.Enqueue(Steps.Call((tool, arguments)), Steps.Say("done"));
        var frames = await RunChildAsync(fx, hash, childId);

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain(because);
        (await ChildrenAsync(fx, childId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_the_parents_turn_stops_its_running_child_without_a_report()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var gate = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.Call((SubagentTools.Name, Spawn())), Steps.SayAfter(gate.Task, "Launched."));
        await using var parent = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "check the backups");
        var admitted = (await parent.UntilAsync(FrameTypes.ToolSuccess)).Found;
        var childId = admitted.Data.GetProperty("card").GetProperty("id").GetString()!;
        await fx.Scheduler.WaitForRequestsAsync(2);

        fx.Scheduler.Enqueue(Steps.Hang(cancelled));
        var task = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == childId);
        await using var child = await fx.OpenTurnAsync(
            hash, messageId: task.MessageId, prompt: "", conversation: childId, shape: r => r.InputId = task.InputId);
        await fx.Scheduler.WaitForRequestsAsync(3);
        var turnId = (await child.UntilAsync(FrameTypes.TurnAdmitted)).Found.Str("turnId")!;
        var parentTurn = (await Harness(fx).WorkAsync("kgsm")).Running.Single(t => t.ConversationId == "c1").TurnId;

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Turn(parentTurn))).IsSuccessStatusCode.Should().BeTrue();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Eventually.Holds(async () => (await ChildrenAsync(fx)).Single().State == SubagentStates.Stopped, "the child is stopped");
        (await ChildrenAsync(fx)).Single().ParentTold.Should().BeNull("the parent asked for the stop");
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
        turnId.Should().NotBeNullOrEmpty();
        gate.TrySetResult();
    }
}
