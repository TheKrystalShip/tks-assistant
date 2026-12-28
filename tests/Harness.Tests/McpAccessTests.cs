extern alias Sample;

using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The headers each call to an agent carries, and what the agent's header source refusing a person does: the person's calls
/// are told so in words and do nothing, and the work nobody watches waits,
/// and goes on when the source says the person's access is back.
/// </summary>
public class McpAccessTests
{
    private const string Una = McpWorld.Subject;

    // A reminder of the conversation, due in ten minutes.
    private static Task RemindAsync(McpWorld world)
    {
        var now = world.Harness.Clock.GetUtcNow();
        return world.Harness.Services.GetRequiredService<IMonitorStore>().SaveAsync(new MonitorRecord
        {
            Id = "m_test", Plugin = "sample", Subject = Una, DisplayName = "Una", ConversationId = "c1", Zone = "UTC",
            Description = "Check the book", Prompt = "Tell me what is in the book.", Source = MonitorSources.Clock,
            ClockKind = ClockKinds.Once, ClockAt = now.AddMinutes(10), NextAt = now.AddMinutes(10), Once = true, Arguments = JsonSerializer.SerializeToElement(new Dictionary<string, string>()), CreatedAt = now,
        });
    }

    private static Task FireAsync(McpWorld world) =>
        world.Harness.Services.GetRequiredService<MonitorDriver>().PassAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

    private static Task PassAsync(McpWorld world) => world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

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
        await stream.EndedAsync();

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
    public async Task An_answer_given_after_the_calls_headers_stopped_holding_is_sent_with_new_ones()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Source.Until = world.Harness.Clock.GetUtcNow().AddMinutes(5);
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(hash);
        var asked = await stream.AskedAsync();
        var before = world.Source.Asked.Count(a => a.Subject == Una);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(6));
        world.Source.Until = world.Harness.Clock.GetUtcNow().AddMinutes(5);
        await world.AnswerAskAsync(stream.Id, asked.Request.RequestId, "once");
        await stream.EndedAsync();

        world.Source.Asked.Count(a => a.Subject == Una).Should().Be(before + 1);
        world.Recipes.Find("ramen").Should().BeNull();
    }

    [Fact]
    public async Task A_person_whose_access_ended_while_they_were_asked_is_told_so()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Source.Until = world.Harness.Clock.GetUtcNow().AddMinutes(5);
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(hash);
        var asked = await stream.AskedAsync();
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(6));
        world.Source.Refused[Una] = FakeHeaderSource.Ended;
        await world.AnswerAskAsync(stream.Id, asked.Request.RequestId, "once");

        (await stream.EndedAsync()).Failed().Single().Text.Should().Contain(FakeHeaderSource.Ended.Text);
        world.Recipes.Find("ramen").Should().NotBeNull();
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
        var frames = await stream.EndedAsync();

        frames.Failed().Single().Text.Should().Contain(FakeHeaderSource.Ended.Text);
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
        var frames = await stream.EndedAsync();

        frames.Failed().Single().Text.Should().Contain(FakeHeaderSource.Passing.Text);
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
        var frames = await stream.EndedAsync();

        frames.Failed().Single().Text.Should().Contain("Recipes could not be reached").And.Contain("nothing was done");
        (await world.Headers.AccessAsync("sample", Una, CancellationToken.None)).State.Should().Be(AgentAccessState.Unknown);
    }

    // ---- work nobody watches ------------------------------------------------------------------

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
    public async Task A_wake_held_for_a_refused_person_waits_and_runs_once_their_access_is_back()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await RemindAsync(world);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        world.Source.Refused[Una] = FakeHeaderSource.Ended;

        await PassAsync(world);
        await PassAsync(world);

        world.Harness.Scheduler.Requests.Should().BeEmpty("the model was never asked");
        (await QueuedAsync(world)).Should().Be(1, "the wake waits");

        world.Source.Refused.Remove(Una);
        await world.ResumeAsync();
        world.Harness.Scheduler.Enqueue(Steps.Say("Here is the book."));
        await using var follower = await world.FollowAsync(Una);
        await PassAsync(world);
        await follower.HappenedAsync<TurnEndedEvent>();

        world.Harness.Scheduler.Requests.Should().ContainSingle();
    }
}
