extern alias Sample;

using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The headers each call to an agent carries, and what the agent's header source refusing a person does: the person's calls
/// are told so in words and do nothing, and the work nobody watches is held as suspended, says so once in its conversation,
/// and goes on when the source says the person's access is back.
/// </summary>
public class McpAccessTests
{
    private const string Una = McpWorld.Subject;

    private static async Task<ScheduleSpec> ScheduleAsync(McpWorld world, ScheduleCheck? check = null)
    {
        var due = world.Harness.Clock.GetUtcNow().AddMinutes(10);
        var spec = new ScheduleSpec(
            "s_test", "Check the book", "Tell me what is in the book.", ScheduleKinds.Once, due, null, null, "UTC",
            check, null, Una, "Una", world.Harness.Clock.GetUtcNow());
        await world.Harness.Services.GetRequiredService<IConversationStore>().AddScheduleAsync(
            "sample", ConversationKeys.Of(Una, "c1"), spec);
        return spec;
    }

    private static ScheduleCheck PancakeCheck() => new(
        "list_recipes", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["query"] = "pan" }), "pancakes", "There are pancakes.");

    private static Task FireAsync(McpWorld world) =>
        world.Harness.Services.GetRequiredService<ScheduleBook>().FireDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

    private static Task PassAsync(McpWorld world) => world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

    private static async Task<IReadOnlyList<ScheduleRunInfo>> RunsAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<ScheduleBook>().OfAsync("sample", Una, "c1", CancellationToken.None)).Single().Runs;

    private static async Task<ConversationHistory> HistoryAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync("sample", Una, "c1", world.Harness.Clock.GetUtcNow(), CancellationToken.None)).Value!;

    private static async Task<int> QueuedAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Count;

    // ---- the headers of a call ----------------------------------------------------------------

    [Fact]
    public async Task A_call_as_the_person_carries_the_headers_the_source_gave_for_them_and_says_whether_anyone_watches()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("Pancakes."));

        await using var stream = await world.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var asked = world.Source.Asked.Last(a => a.Subject is not null);
        (asked.Agent, asked.Subject, asked.Attended).Should().Be(("sample", Una, true));
        FakeHeaderSource.SubjectOf(world.Tap.Sent.Single(s => s.Body.Contains("\"tools/call\"", StringComparison.Ordinal)).Bearer)
            .Should().Be(Una);
    }

    [Fact]
    public async Task Headers_are_kept_until_shortly_before_they_stop_holding_and_asked_for_on_every_call_when_they_say_no_time()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        var headers = world.Headers;
        world.Source.Until = world.Harness.Clock.GetUtcNow().AddMinutes(5);

        await headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        await headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromSeconds(260));
        await headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromSeconds(20));
        world.Source.Until = null;
        await headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        await headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);

        world.Source.Asked.Count(a => a.Subject == Una)
            .Should().Be(3, "the five minutes, less the 30 seconds they are not trusted for, are over after 270; then each call asks");
    }

    [Fact]
    public async Task One_question_per_person_is_open_at_a_time_and_another_persons_does_not_wait_on_it()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Source.Gate = async asked =>
        {
            if (asked.Subject != Una)
                return;
            entered.TrySetResult();
            await release.Task;
        };

        var first = world.Headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        await entered.Task;
        var second = world.Headers.ForPersonAsync("sample", Una, attended: true, CancellationToken.None);
        (await world.Headers.ForPersonAsync("sample", "user-2", attended: true, CancellationToken.None)).Should().ContainKey("Authorization");

        second.IsCompleted.Should().BeFalse();
        world.Source.Asked.Count(a => a.Subject == Una).Should().Be(1, "the second waits for the first");
        release.SetResult();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task An_agent_with_no_source_is_called_with_its_configured_headers_and_every_person_stands()
    {
        await using var world = new McpWorld(settings: new Dictionary<string, string?>
        {
            ["Assistant:Agents:sample:HeaderSource"] = "",
            ["Assistant:Agents:sample:Headers:Authorization"] = "Bearer fixed-key",
        });

        var opening = await world.Headers.ForAgentAsync("sample", CancellationToken.None);
        var access = await world.Headers.AccessAsync("sample", Una, CancellationToken.None);

        opening.Should().Contain("Authorization", "Bearer fixed-key");
        access.State.Should().Be(AgentAccessState.Active);
        world.Source.Asked.Should().BeEmpty();
    }

    // ---- a call the source refuses ------------------------------------------------------------

    [Fact]
    public async Task A_call_the_source_refuses_lastingly_is_told_so_in_its_words_ends_the_turn_and_nothing_is_done()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Source.Refused[Una] = FakeHeaderSource.Ended;
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Sign in again."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain(FakeHeaderSource.Ended.Text);
        world.Recipes.Find("ramen").Should().NotBeNull();
        world.Harness.Scheduler.Requests.Should().ContainSingle("the turn ends after the round that met the refusal");
    }

    [Fact]
    public async Task A_call_the_source_refuses_for_now_is_a_failure_the_model_reads_and_the_turn_goes_on()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Source.Refused[Una] = FakeHeaderSource.Passing;
        world.Harness.Scheduler.Enqueue(Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("Recipes is busy."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain(FakeHeaderSource.Passing.Text);
        world.Harness.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_source_that_cannot_be_asked_is_a_failure_that_names_the_agent_and_holds_nothing()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Source.Down = true;
        world.Harness.Scheduler.Enqueue(Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("Not now."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("Recipes could not be reached").And.Contain("nothing was done");
        (await world.Headers.AccessAsync("sample", Una, CancellationToken.None)).State.Should().Be(AgentAccessState.Unknown);
    }

    // ---- work nobody watches ------------------------------------------------------------------

    [Fact]
    public async Task A_schedule_due_while_the_person_is_refused_is_suspended_once_says_why_and_fires_late_when_their_access_is_back()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Source.Refused[Una] = FakeHeaderSource.Ended;
        world.Harness.Clock.Advance(TimeSpan.FromHours(3));

        await FireAsync(world);
        await FireAsync(world);

        var suspended = (await RunsAsync(world)).Should().ContainSingle().Subject;
        suspended.Outcome.Should().Be(ScheduleOutcomes.Suspended);
        suspended.Detail.Should().Be(FakeHeaderSource.Ended.Notice);
        var notice = (await HistoryAsync(world)).Entries.Should().ContainSingle(e => e.Kind == HistoryEntryKinds.Notice).Subject;
        notice.Notice.Should().Be($"The schedule Check the book is suspended: {FakeHeaderSource.Ended.Notice}.");
        (await QueuedAsync(world)).Should().Be(0);

        world.Source.Refused.Remove(Una);
        await world.ResumeAsync();
        await FireAsync(world);

        (await RunsAsync(world)).Select(r => r.Outcome).Should().Equal(ScheduleOutcomes.Suspended, ScheduleOutcomes.Missed);
        (await QueuedAsync(world)).Should().Be(1);
    }

    [Fact]
    public async Task A_refusal_is_kept_for_a_while_so_a_held_person_does_not_ask_the_source_on_every_look()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        world.Source.Refused[Una] = FakeHeaderSource.Ended;

        await world.Headers.AccessAsync("sample", Una, CancellationToken.None);
        await world.Headers.AccessAsync("sample", Una, CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.Headers.AccessAsync("sample", Una, CancellationToken.None);

        world.Source.Asked.Count(a => a.Subject == Una).Should().Be(2);
    }

    [Fact]
    public async Task A_wake_held_for_a_refused_person_is_not_started_says_so_once_and_runs_once_their_access_is_back()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        world.Source.Refused[Una] = FakeHeaderSource.Ended;

        await PassAsync(world);
        await PassAsync(world);

        world.Harness.Scheduler.Requests.Should().BeEmpty("the model was never asked");
        (await QueuedAsync(world)).Should().Be(1, "the wake waits");
        (await RunsAsync(world)).Count(r => r.Outcome == ScheduleOutcomes.Suspended).Should().Be(1);

        world.Source.Refused.Remove(Una);
        await world.ResumeAsync();
        world.Harness.Scheduler.Enqueue(Steps.Say("Here is the book."));
        await using var follower = await SseStream.OpenAsync(world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));
        await PassAsync(world);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Harness.Scheduler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_check_that_meets_a_refusal_suspends_the_wake_and_keeps_it_for_when_the_persons_access_is_back()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, PancakeCheck());
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);

        // The pass found the person standing; the source refuses the check's own call, which is the first to find out.
        var looked = 0;
        world.Source.Gate = asked =>
        {
            if (asked.Subject == Una && ++looked == 2)
                world.Source.Refused[Una] = FakeHeaderSource.Ended;
            return Task.CompletedTask;
        };
        await PassAsync(world);

        var runs = await RunsAsync(world);
        runs.Select(r => r.Outcome).Should().NotContain(ScheduleOutcomes.Failed);
        runs.Last().Outcome.Should().Be(ScheduleOutcomes.Suspended);
        world.Harness.Scheduler.Requests.Should().BeEmpty();
        (await QueuedAsync(world)).Should().Be(1, "the input is kept");

        world.Source.Gate = null;
        world.Source.Refused.Remove(Una);
        await world.ResumeAsync();
        world.Harness.Scheduler.Enqueue(Steps.Say("There are pancakes in the book."));
        await using var follower = await SseStream.OpenAsync(world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));
        await PassAsync(world);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Harness.Scheduler.Requests.Should().ContainSingle("the wake that waited has now run");
        (await RunsAsync(world)).Select(r => r.Outcome).Should().NotContain(ScheduleOutcomes.Failed);
    }

    [Fact]
    public async Task A_wake_whose_check_matches_is_started_by_the_harness_as_the_person_on_a_turn_nobody_started()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, PancakeCheck());
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        world.Harness.Scheduler.Enqueue(Steps.Say("There are pancakes in the book."));
        await using var follower = await SseStream.OpenAsync(
            world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

        await PassAsync(world);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Source.Asked.Where(a => a.Subject == Una).Should().OnlyContain(a => !a.Attended, "nobody started the turn the check stands for");
        var request = world.Harness.Scheduler.Requests.Last();
        request.Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content.Contains("Tell me what is in the book."));
        (await RunsAsync(world)).Select(r => r.Outcome).Should().Contain(ScheduleOutcomes.Woke);
    }

    [Fact]
    public async Task A_wake_whose_check_does_not_match_starts_nothing_and_the_schedule_says_why()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, new ScheduleCheck(
            "list_recipes", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["query"] = "sushi" }), "pancakes", "There are pancakes."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);

        await PassAsync(world);

        world.Harness.Scheduler.Requests.Should().BeEmpty("the model was never asked");
        (await RunsAsync(world)).Last().Outcome.Should().Be(ScheduleOutcomes.Skipped);
        (await QueuedAsync(world)).Should().Be(0);
    }

    [Fact]
    public async Task A_subscription_of_a_refused_person_is_suspended_and_says_so_in_its_conversation()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.LoadSkill(HarnessSkills.Cron), Steps.Call((EventsSubscribe, """{"event":"recipe.added","arguments":{"cuisine":"french"},"title":"French recipes"}""")), Steps.Say("Done."));
        await using (var stream = await world.Harness.OpenTurnAsync(hash, "m1", "follow it", "c1", agent: "sample"))
        {
            var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
            using var client = world.Client();
            await client.PostAsync(
                HarnessRoutes.PermissionReply(Una, before.First().Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
                JsonContent.Create(new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost));
            await stream.ReadToEndAsync();
        }

        world.Source.Refused[Una] = FakeHeaderSource.Ended;
        await world.Harness.Services.GetRequiredService<TheKrystalShip.Harness.Events.EventBook>()
            .PollDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

        (await world.Harness.Services.GetRequiredService<IEventStore>().ListAsync("sample", Una)).Single().Suspended
            .Should().Be(FakeHeaderSource.Ended.Notice);
        (await HistoryAsync(world)).Entries.Single(e => e.Kind == HistoryEntryKinds.Notice).Notice
            .Should().Be($"The subscription French recipes is suspended: {FakeHeaderSource.Ended.Notice}.");
    }

    private const string EventsSubscribe = TheKrystalShip.Harness.Events.EventTools.Subscribe;
}
