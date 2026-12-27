using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What a sub-agent's report says of how its run ended: done, part of the work because a limit ended it, or failed with
/// what it had written by then.
/// </summary>
public class SubagentReportTests
{
    private const string Una = "user-1";
    private const string Invalid = "{}";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static LocalHarness Harness(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>();

    private static ModelStep Spawn(params string[] descriptions) =>
        Steps.Call([.. descriptions.Select(d => (SubagentTools.Name, $$"""{"description":"{{d}}","prompt":"Check {{d}}"}"""))]);

    // One sub-agent, started by a turn that has ended.
    private static async Task<string> SpawnAsync(HarnessFixture fx, string hash)
    {
        fx.Scheduler.Enqueue(Spawn("Backups"), Steps.Say("Launched."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "p1", prompt: "check the backups");
        return (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.ToolSuccess).Data
            .GetProperty("card").GetProperty("id").GetString()!;
    }

    private static async Task<IReadOnlyList<Frame>> RunAsync(HarnessFixture fx, string hash, string childId, params ModelStep[] steps)
    {
        fx.Scheduler.Enqueue(steps);
        var task = (await Harness(fx).WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == childId);
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: task.MessageId, prompt: "", conversation: childId, shape: r => r.InputId = task.InputId);
        return await stream.ReadToEndAsync();
    }

    private static async Task<(PendingInput Input, SourceReport Report)> ReportAsync(HarnessFixture fx)
    {
        await Harness(fx).TurnsIdleAsync();
        var input = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Single();
        return (input, input.Source!.Reports!.Single());
    }

    private static async Task<SubagentInfo> ChildAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory))!.Subagents.Single();
    }

    [Fact]
    public async Task A_run_that_reached_its_step_limit_reports_part_of_the_work()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Steps = 3 });
        var childId = await SpawnAsync(fx, hash);

        var frames = await RunAsync(
            fx, hash, childId, Steps.Call(("get_status", Invalid)), Steps.Call(("get_status", Invalid)), Steps.Say("Two of nine looked at."));

        frames[^1].Str("outcome").Should().Be("capHit");
        var (input, report) = await ReportAsync(fx);
        input.Text.Should().Be(
            $"<background-result kind=\"subagent\" sessionID=\"{childId}\" state=\"partial\" description=\"Backups\">\n"
            + "This is only part of the work. The subagent reached its limit of steps before it was done. "
            + $"A follow-up with this sessionID goes on with the work.\n<quoted source=\"report\">\nTwo of nine looked at.\n</quoted>\n{SubagentTools.AsData}\n</background-result>");
        report.Should().BeEquivalentTo(new SourceReport
        {
            Id = childId, Title = "Backups", State = SubagentStates.Partial, Limit = SubagentLimits.Steps, Steps = 3, Text = "Two of nine looked at.",
        });
        var child = await ChildAsync(fx);
        (child.State, child.Limit, child.Steps).Should().Be((SubagentStates.Partial, SubagentLimits.Steps, 3));
        child.ReportedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_run_the_loop_guard_closed_reports_part_of_the_work_though_its_turn_ended_ok()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var childId = await SpawnAsync(fx, hash);

        // A surface follows the turn, so the guard has the model answer rather than ending the turn itself.
        var frames = await RunAsync(
            fx, hash, childId, [.. Enumerable.Repeat(Steps.Call(("get_status", Invalid)), 6), Steps.Say("I could not read it.")]);

        frames[^1].Str("outcome").Should().Be("ok");
        var (input, report) = await ReportAsync(fx);
        input.Text.Should().Contain("state=\"partial\"").And.Contain(
            "This is only part of the work. The subagent went on repeating the same calls and was ended before it was done.");
        (report.State, report.Limit, report.Text).Should().Be((SubagentStates.Partial, SubagentLimits.LoopGuard, "I could not read it."));
        report.Steps.Should().BeNull("the guard ended it, not a count");
        (await ChildAsync(fx)).Limit.Should().Be(SubagentLimits.LoopGuard);
    }

    [Fact]
    public async Task An_interrupted_run_reports_what_it_had_written_beside_the_reason()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:DefaultToolTimeout"] = "00:00:00.05" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { ToolTimeout = ToolTimeouts.Interrupt });
        var childId = await SpawnAsync(fx, hash);

        var frames = await RunAsync(fx, hash, childId, SayAndCall("Terraria has none so far.", "get_status", """{"name":"terraria-1"}"""));

        frames[^1].Str("code").Should().Be("interrupted");
        var why = frames[^1].Str("message")!;
        var (input, report) = await ReportAsync(fx);
        input.Text.Should().Contain("state=\"error\"").And.Contain($"{why}\n\nBefore that it had written:\n<quoted source=\"report\">\nTerraria has none so far.\n</quoted>\n{SubagentTools.AsData}\n</background-result>");
        report.Should().BeEquivalentTo(new SourceReport
        {
            Id = childId, Title = "Backups", State = SubagentStates.Failed, Reason = why, Text = "Terraria has none so far.",
        });
        (await ChildAsync(fx)).Reason.Should().Be(why);
    }

    [Fact]
    public async Task A_run_that_failed_before_it_wrote_anything_reports_the_reason_alone()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var childId = await SpawnAsync(fx, hash);

        await RunAsync(fx, hash, childId, Steps.Fail("the model server is away"));

        var (_, report) = await ReportAsync(fx);
        report.State.Should().Be(SubagentStates.Failed);
        report.Reason.Should().NotBeNullOrEmpty();
        report.Text.Should().BeNull();
    }

    // A round that writes beside the call it makes.
    private static ModelStep SayAndCall(string text, string tool, string arguments) => (_, _) => WriteAsync(
        new LlmStreamChunk(text, null, false),
        new LlmStreamChunk(null, [new LlmToolCall(new Tool(tool), ToolArguments.Parse(arguments))], false),
        new LlmStreamChunk(null, null, true, new LlmUsage(100, 20, 4096)));

    private static async IAsyncEnumerable<LlmStreamChunk> WriteAsync(params LlmStreamChunk[] chunks)
    {
        foreach (var chunk in chunks)
            yield return chunk;
        await Task.CompletedTask;
    }
}
