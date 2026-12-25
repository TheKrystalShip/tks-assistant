using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A turn that handed its work to sub-agents ends on the reply that says so: the to-do list's open items wait for the reports,
/// and a promise to come back is backed by them. Both gates hold a turn again once no sub-agent has anything left to report.
/// </summary>
public class SubagentGateTests
{
    private const string Una = "user-1";
    private const string Promise = "I've started them. I'll let you know the totals as soon as they finish.";
    private const string Invented = "Friday needs 6 eggs, Saturday 12 and Sunday 8.";

    private static LocalHarness Harness(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>();

    private static (string, string) Child(string name) => (SubagentTools.Name, $$"""{"description":"{{name}}","prompt":"Count {{name}}"}""");

    private static (string, string) Todos(string status) =>
        ("todowrite", $$"""{"todos":[{"content":"Sum up what the subagents counted","status":"{{status}}"}]}""");

    private static IEnumerable<string> GatesOf(IEnumerable<Frame> frames) =>
        frames.Where(f => f.Type == FrameTypes.TurnGated).Select(f => f.Str("gate")!)
            .Concat(frames.Where(f => f.Type == FrameTypes.TextReset && f.Data.TryGetProperty("hook", out _))
                .Select(f => f.Data.GetProperty("hook").GetProperty("hook").GetString()!));

    private static async Task<IReadOnlyList<Frame>> SayAsync(HarnessFixture fx, string hash, string messageId, params ModelStep[] steps)
    {
        fx.Scheduler.Enqueue(steps);
        await using var stream = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: "how many eggs does each meal take?");
        return await stream.ReadToEndAsync();
    }

    // Starts the one piece of work that is due in the conversation, and answers its frames.
    private static async Task<IReadOnlyList<Frame>> RunDueAsync(HarnessFixture fx, string hash, string conversation, params ModelStep[] steps)
    {
        fx.Scheduler.Enqueue(steps);
        var work = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == conversation);
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: work.MessageId, prompt: "", conversation: conversation, shape: r => r.InputId = work.InputId);
        var frames = await stream.ReadToEndAsync();
        await Harness(fx).TurnsIdleAsync();
        return frames;
    }

    private static async Task<IReadOnlyList<string>> ChildrenAsync(HarnessFixture fx) =>
        [.. (await fx.Services.GetRequiredService<SubagentBook>().InfosAsync("kgsm", "user-1:c1", CancellationToken.None)).Select(i => i.Id)];

    [Fact]
    public async Task A_turn_that_started_sub_agents_ends_on_its_promise_and_is_not_sent_on_to_invent_their_results()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        // What a small model does when the list sends it on with nothing to finish it with.
        var frames = await SayAsync(
            fx, hash, "p1", Steps.Call(Todos("pending"), Child("Friday"), Child("Saturday")), Steps.Say(Promise),
            Steps.Call(Todos("completed")), Steps.Say(Invented));

        frames[^1].Str("text").Should().Be(Promise);
        GatesOf(frames).Should().BeEmpty();
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task With_no_sub_agent_both_gates_send_the_same_reply_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        // The promise alone: with none launched, a reply that says some were is taken back for that first.
        const string promise = "I'll let you know as soon as they finish.";
        var frames = await SayAsync(
            fx, hash, "p1", Steps.Call(Todos("pending")), Steps.Say(promise), Steps.Call(Todos("completed")), Steps.Say(promise),
            Steps.Say("Ask me again later."));

        GatesOf(frames).Should().Equal(TurnGates.Todo, "unbacked-follow-up");
    }

    [Fact]
    public async Task A_sub_agent_that_ended_before_the_reply_did_has_its_report_still_to_tell()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.Call(Todos("pending"), Child("Friday")), Steps.SayAfter(gate.Task, Promise));
        await using var parent = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "how many eggs?");
        await fx.Scheduler.WaitForRequestsAsync(2);

        var child = (await ChildrenAsync(fx)).Single();
        fx.Scheduler.Enqueue(Steps.Say("9"));
        var task = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == child);
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: task.MessageId, prompt: "", conversation: child, shape: r => r.InputId = task.InputId))
            await stream.ReadToEndAsync();
        await Eventually.Holds(
            async () => (await fx.Services.GetRequiredService<SubagentBook>().AtWorkAsync("kgsm", "user-1:c1", new HashSet<string>(), CancellationToken.None)).Count == 0,
            "the sub-agent has reported and works no longer");
        gate.SetResult();

        var frames = await parent.ReadToEndAsync();
        frames[^1].Str("text").Should().Be(Promise);
        GatesOf(frames).Should().BeEmpty();
    }

    [Fact]
    public async Task The_turn_that_tells_the_reports_is_held_to_its_list_and_its_promises()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "p1", Steps.Call(Todos("pending"), Child("Friday")), Steps.Say(Promise));
        await RunDueAsync(fx, hash, (await ChildrenAsync(fx)).Single(), Steps.Say("9"));

        var frames = await RunDueAsync(
            fx, hash, "c1", Steps.Say(Promise), Steps.Call(Todos("completed")), Steps.Say(Promise), Steps.Say("Friday takes 9 eggs."));

        frames[0].Data.GetProperty("source").GetProperty("kind").GetString().Should().Be(InputSources.SubagentReport);
        GatesOf(frames).Should().Equal(TurnGates.Todo, "unbacked-follow-up");
        frames[^1].Str("text").Should().EndWith("Friday takes 9 eggs.");
    }

    [Fact]
    public async Task A_turn_that_tells_a_report_while_another_sub_agent_works_ends_on_what_it_has()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "p1", Steps.Call(Todos("pending"), Child("Friday"), Child("Saturday")), Steps.Say(Promise));
        await RunDueAsync(fx, hash, (await ChildrenAsync(fx))[0], Steps.Say("9"));
        fx.Clock.Advance(TimeSpan.FromMinutes(10));

        const string soFar = "Friday takes 9 eggs. I'll let you know about Saturday.";
        var frames = await RunDueAsync(fx, hash, "c1", Steps.Say(soFar), Steps.Call(Todos("completed")), Steps.Say(Invented));

        frames[^1].Str("text").Should().Be(soFar);
        GatesOf(frames).Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_in_the_background_backs_a_promise_and_leaves_the_list_its_say()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Harness:Shell:Enabled"] = "true",
            ["Harness:Shell:Ask"] = "none",
            ["Harness:Shell:Directory"] = Directory.CreateTempSubdirectory("gate-tests-").FullName,
        });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        // A server left running would keep the list from ever holding a turn.
        var frames = await SayAsync(
            fx, hash, "p1", Steps.Call(Todos("pending"), (ShellTool.Name, """{"command":"sleep 600","background":true}""")),
            Steps.Say(Promise), Steps.Call(Todos("completed")), Steps.Say(Promise));

        GatesOf(frames).Should().Equal(TurnGates.Todo);
        frames[^1].Str("text").Should().EndWith(Promise);
    }
}
