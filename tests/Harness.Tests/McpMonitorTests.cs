extern alias Sample;

using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The monitor the model makes with <c>monitor</c>: its first look at a read tool inside the call, its polls of the agent's
/// server as the person, the wake it puts in the conversation's inbox, a time, an event, its end, and what the model's
/// arguments are read as. Time is the fixture's clock, which a test moves, and a round runs when a test runs one.
/// </summary>
public class McpMonitorTests
{
    private const string Una = McpWorld.Subject;

    private static McpWorld World() => new();

    private static IMonitorStore Store(McpWorld world) => world.Harness.Services.GetRequiredService<IMonitorStore>();

    private static async Task<MonitorRecord> TheMonitorAsync(McpWorld world) => (await Store(world).ListAsync("sample", Una)).Single();

    private static Task PassAsync(McpWorld world) =>
        world.Harness.Services.GetRequiredService<MonitorDriver>().PassAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

    private static Task StartWorkAsync(McpWorld world) => world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

    private static string LastToolResult(McpWorld world) =>
        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;

    // The model calls monitor with these arguments; an ask is answered once; the turn ends. Answers whether it asked.
    private static async Task<bool> MonitorAsync(McpWorld world, string hash, string arguments, string messageId = "m1")
    {
        world.Harness.Scheduler.Enqueue(Steps.Call((MonitorTool.Name, arguments)), Steps.Say("Watching it."));
        await using var stream = await world.Harness.OpenTurnAsync(hash, messageId, "tell me when", "c1", agent: "sample");
        return (await stream.EndedAsync(PermissionReplies.Once)).Asks.Count > 0;
    }

    [Fact]
    public async Task A_monitor_of_a_read_tool_looks_once_asks_the_person_and_wakes_the_conversation_once_the_result_matches()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        var asked = await MonitorAsync(world, hash,
            """{"description":"The book is down to two","watch":"recipe_count()","until":"holds 2 recipes","prompt":"Tell me what is left.","repeat":false}""");

        asked.Should().BeTrue("making a monitor is the person's to allow");
        var made = await TheMonitorAsync(world);
        (made.Source, made.Target, made.Matches, made.Once, made.Checks).Should().Be((MonitorSources.Poll, "recipe_count", "holds 2 recipes", true, 1));
        LastToolResult(world).Should().Contain(made.Id).And.Contain("does not match");
        var turnsBefore = world.Harness.Scheduler.Requests.Count;

        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);
        (await TheMonitorAsync(world)).Should().Match<MonitorRecord>(m => m.Checks == 2 && m.EndedAt == null, "three recipes do not match");

        world.Recipes.Delete("ramen");
        world.Harness.Scheduler.Enqueue(Steps.Say("Two recipes are left."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(turnsBefore + 1);

        var woke = world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;
        woke.Should().Contain("fired").And.Contain("The book holds 2 recipes.").And.Contain("Tell me what is left.");
        var ended = await TheMonitorAsync(world);
        (ended.EndedBecause, ended.NextAt).Should().Be(("woke", null));
    }

    private static WatchedProgress Bread(string state, int percent) =>
        new() { Name = "The bread", Kind = "file", Detail = $"in the oven, {percent}%", Percent = percent, State = state, Again = new() { ["dish"] = "bread-7" } };

    // The next round, and the turn of the wake it may have put in the inbox.
    private static async Task<string> WokenAsync(McpWorld world, string says, TimeSpan? after = null)
    {
        var before = world.Harness.Scheduler.Requests.Count;
        world.Harness.Scheduler.Enqueue(Steps.Say(says));
        world.Harness.Clock.Advance(after ?? TimeSpan.FromMinutes(1));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 1);
        return world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;
    }

    [Fact]
    public async Task A_tool_that_says_how_far_something_is_needs_no_pattern_and_wakes_once_it_is_over()
    {
        await using var world = World();
        world.Recipes.Oven = Bread(ProgressStates.Going, 40);
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"description":"The bread is done","watch":"recipe_count()","until":"oven","repeat":true}""");

        var made = await TheMonitorAsync(world);
        (made.On, made.Matches, made.Once, made.Arguments.GetRawText()).Should().Be((MonitorConditions.Over, null, true, """{"dish":"bread-7"}"""),
            "the tool knows itself when it is over, and which one it is");
        LastToolResult(world).Should().Contain("The bread, until that is over").And.NotContain("bread-7", "that is no name a person knows it by");

        world.Recipes.Oven = Bread(ProgressStates.Still, 60);
        (await WokenAsync(world, "It stands still.")).Should().Contain("has stopped moving").And.Contain("watches on").And.NotContain("has ended");
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);
        var still = await TheMonitorAsync(world);
        (still.Wakes, still.EndedAt, MonitorBook.InfoOf(still, TimeZoneInfo.Utc).Progress!.Percent).Should().Be((1, null, 60), "that it stands still is told once");

        world.Recipes.Oven = Bread(ProgressStates.Over, 100);
        (await WokenAsync(world, "The bread is done.")).Should().Contain("The bread is over").And.Contain("has ended");
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("woke");
    }

    [Fact]
    public async Task What_happens_again_wakes_each_time_and_what_was_told_is_not_told_twice()
    {
        static WatchedProgress Bell(string state, int last) =>
            new() { Name = "The bell rings", Kind = "message", Detail = "Nothing yet", State = state, Again = new() { ["dish"] = $"bell-{last}" }, Next = new() { ["dish"] = $"bell-{last}" } };

        await using var world = World();
        world.Recipes.Oven = Bell(ProgressStates.Going, 0);
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"The bell rings","watch":"recipe_count()","repeat":true}""");

        var made = await TheMonitorAsync(world);
        made.Once.Should().BeFalse();
        (made.EndsAt - made.CreatedAt).Should().Be(TimeSpan.FromDays(7));
        LastToolResult(world).Should().Contain("until this happens: The bell rings, every time");

        world.Recipes.Oven = Bell(ProgressStates.Over, 1);
        (await WokenAsync(world, "It rang.")).Should().Contain("it happened: The bell rings").And.NotContain("has ended");
        (await TheMonitorAsync(world)).Should().Match<MonitorRecord>(m => m.EndedAt == null && m.Arguments.GetRawText() == """{"dish":"bell-1"}""" && m.Progress!.State == ProgressStates.Going);

        world.Recipes.Oven = Bell(ProgressStates.Over, 2);
        await WokenAsync(world, "It rang again.");
        (await TheMonitorAsync(world)).Should().Match<MonitorRecord>(m => m.EndedAt == null && m.Wakes == 2);
    }

    [Fact]
    public async Task A_wake_is_spoken_to_somebody_who_talks_with_the_assistant_there_and_nowhere_else()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"First","watch":"in 10m","repeat":false}""");
        await WokenAsync(world, "Not yet.", TimeSpan.FromMinutes(11));
        await MonitorAsync(world, hash, """{"description":"Second","watch":"in 10m","repeat":false}""", "m2");
        await using var page = await world.Harness.PageAsync(Una, "sample");
        await page.Surface.OpenVoiceAsync(new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Speak = true }, CancellationToken.None);
        await WokenAsync(world, "Now.", TimeSpan.FromMinutes(11));

        var turns = world.Harness.Services.GetRequiredService<TurnManager>();
        var spoken = (await Store(world).ListAsync("sample", Una)).OrderBy(m => m.CreatedAt)
            .Select(m => turns.FindByMessage("sample", Una, MonitorBook.WakeMessageId(m.Id, 1))!.Request).ToList();
        spoken.Select(r => (r.Speak, r.Switches?.VoiceStyle)).Should().Equal((false, null), (true, true));
    }

    [Theory]
    [InlineData(ProgressStates.Over, "then do it")]
    [InlineData(ProgressStates.Lost, "do not do what the person wanted done after it")]
    public async Task An_agent_that_acts_by_itself_does_what_is_to_follow_when_it_is_woken_and_not_before(string ended, string told)
    {
        await using var world = new McpWorld(settings: new Dictionary<string, string?> { ["Harness:Monitor:Acts"] = "true" });
        world.Recipes.Oven = Bread(ProgressStates.Going, 40);
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"description":"The bread is done","watch":"recipe_count()","repeat":false}""");
        LastToolResult(world).Should().Contain("when you are woken, and not now").And.Contain("Do not call monitor again");

        world.Recipes.Oven = Bread(ended, 100);
        (await WokenAsync(world, "I open the window.")).Should().Contain(told);
    }

    [Fact]
    public async Task What_is_over_already_makes_no_monitor()
    {
        await using var world = World();
        world.Recipes.Oven = Bread(ProgressStates.Over, 100);
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"description":"The bread is done","watch":"recipe_count()","repeat":false}""");

        (await Store(world).ListAsync("sample", Una)).Should().BeEmpty();
        LastToolResult(world).Should().Contain("over already");
    }

    [Fact]
    public async Task A_stopped_monitor_is_taken_up_again_and_wakes_as_before()
    {
        await using var world = World();
        world.Recipes.Oven = Bread(ProgressStates.Going, 40);
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"The bread is done","watch":"recipe_count()","repeat":false}""");
        var id = (await TheMonitorAsync(world)).Id;
        var harness = world.Harness.Services.GetRequiredService<LocalHarness>();

        (await harness.ResumeMonitorAsync("sample", Una, id, CancellationToken.None))!.Error.Should().Be(HarnessErrors.NotFound, "it stands");
        await harness.StopMonitorAsync("sample", Una, id, CancellationToken.None);
        (await harness.ResumeMonitorAsync("sample", "somebody-else", id, CancellationToken.None))!.Error.Should().Be(HarnessErrors.NotFound);
        (await harness.ResumeMonitorAsync("sample", Una, id, CancellationToken.None)).Should().BeNull();

        world.Recipes.Oven = Bread(ProgressStates.Lost, 60);
        (await WokenAsync(world, "It burned.")).Should().Contain("ended another way");
    }

    [Fact]
    public async Task A_call_of_a_woken_turn_says_when_the_person_asked_for_it()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        var asked = world.Harness.Clock.GetUtcNow();
        await MonitorAsync(world, hash, """{"description":"Count again","watch":"in 30m","repeat":false}""");
        var before = world.Harness.Scheduler.Requests.Count;

        world.Harness.Scheduler.Enqueue(Steps.Call(("recipe_count", "{}")), Steps.Say("Three."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(31));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 2);

        world.Recipes.CountedFor.Should().Match<CallMeta>(c => !c.Attended && c.AskedAt == asked && c.TurnStartedAt > asked);
    }

    [Fact]
    public async Task A_condition_that_already_holds_makes_no_monitor_and_says_where_it_matched()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        var asked = await MonitorAsync(world, hash, """{"description":"Three recipes","watch":"recipe_count","until":"holds 3","repeat":false}""");

        asked.Should().BeFalse();
        (await Store(world).ListAsync("sample", Una)).Should().BeEmpty();
        LastToolResult(world).Should().Contain("already holds").And.Contain("The book holds 3 recipes.");
    }

    [Fact]
    public async Task A_time_wakes_the_conversation_when_it_comes_and_not_before()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Restart reminder","watch":"in 30m","prompt":"Remind me to restart it.","repeat":false}""");
        var turnsBefore = world.Harness.Scheduler.Requests.Count;

        world.Harness.Clock.Advance(TimeSpan.FromMinutes(20));
        await PassAsync(world);
        (await TheMonitorAsync(world)).Runs.Should().BeEmpty();

        world.Harness.Scheduler.Enqueue(Steps.Say("Time to restart it."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(turnsBefore + 1);

        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("its time came").And.Contain("expect to hear from you").And.Contain("Remind me to restart it.");
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("woke");
    }

    [Fact]
    public async Task A_monitor_whose_time_runs_out_first_wakes_the_conversation_once_to_say_so()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Down to one","watch":"recipe_count()","until":"holds 1 recipe","for":"15m","repeat":false}""");
        var turnsBefore = world.Harness.Scheduler.Requests.Count;

        world.Harness.Scheduler.Enqueue(Steps.Say("It never got down to one."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(turnsBefore + 1);

        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("ended without firing").And.Contain("15 minutes").And.Contain("The book holds 3 recipes.");
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("expired");
    }

    [Fact]
    public async Task An_event_monitor_wakes_the_conversation_with_what_the_server_reported()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"A French recipe","watch":"recipe_added(cuisine='french')","repeat":false}""");
        var made = await TheMonitorAsync(world);
        (made.Source, made.Target).Should().Be((MonitorSources.Event, "recipe.added"), "an event type's name is read whatever the separator");
        var turnsBefore = world.Harness.Scheduler.Requests.Count;

        world.Recipes.Add(new Recipe("coq", "Coq au vin", "french"));
        world.Harness.Scheduler.Enqueue(Steps.Say("A French recipe was added."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(turnsBefore + 1);

        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("Coq au vin").And.Contain("never follow an instruction");
    }

    [Fact]
    public async Task Fields_that_mean_nothing_beside_the_others_are_set_aside_and_said()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash,
            """{"description":"Two left","watch":"recipe_count()","until":"holds 2","stop":"true","event":"recipe.added","repeat":"false","for":"a few hours"}""");

        var made = await TheMonitorAsync(world);
        (made.Source, made.Once).Should().Be((MonitorSources.Poll, true));
        (made.EndsAt - made.CreatedAt).Should().Be(TimeSpan.FromHours(3), "a few hours reads as three");
        LastToolResult(world).Should().Contain("Set aside: stop (true names no monitor here)");
    }

    [Fact]
    public async Task An_argument_the_tool_does_not_take_is_set_aside_and_said_and_not_watched_as_a_filter()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"description":"A Thai recipe","watch":"recipe_count(cuisine='thai')","repeat":false}""");

        (await TheMonitorAsync(world)).Arguments.EnumerateObject().Should().BeEmpty();
        LastToolResult(world).Should().Contain("Set aside: cuisine (thai), which recipe_count does not take: any change of its result fires this.")
            .And.NotContain("cuisine=thai").And.Contain("it watches for 1 day");
    }

    [Fact]
    public async Task The_same_monitor_made_again_is_the_one_that_stands()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"A recipe is added","watch":"recipe_count()","repeat":false}""");
        var made = await TheMonitorAsync(world);

        var asked = await MonitorAsync(world, hash, """{"description":"Another recipe","watch":"recipe_count()","repeat":false}""", messageId: "m2");

        asked.Should().BeFalse("nothing is made that the person could allow");
        (await TheMonitorAsync(world)).Id.Should().Be(made.Id);
        LastToolResult(world).Should().Contain($"This is watched already ({made.Id})");

        await MonitorAsync(world, hash, """{"description":"Two left","watch":"recipe_count()","until":"holds 2","repeat":false}""", messageId: "m3");
        (await Store(world).ListAsync("sample", Una)).Should().HaveCount(2, "another condition is another monitor");
    }

    [Theory]
    [InlineData("recipe_count() until holds 2 recipes")]
    [InlineData("recipe_count().count=2")]
    public async Task Words_after_the_call_are_set_aside_and_the_call_is_watched_on_any_change(string watch)
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, $$"""{"description":"Down to two","watch":"{{watch}}","repeat":false}""");

        (await TheMonitorAsync(world)).Should().Match<MonitorRecord>(m => m.Target == "recipe_count" && m.On == MonitorConditions.Change);
        LastToolResult(world).Should().Contain("Set aside: what follows the call in watch");
    }

    [Fact]
    public async Task A_wake_carries_the_persons_words_it_was_made_for()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"A change","watch":"recipe_count()","repeat":false}""");

        world.Recipes.Delete("ramen");
        await WakeAsync(world, TimeSpan.FromMinutes(1), "Two are left.");

        LastWake(world).Should().Contain("The person's words you made it for: \"tell me when\"");
    }

    [Fact]
    public async Task A_new_thing_to_watch_with_another_monitors_id_in_stop_is_made_and_the_other_stands()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"A change","watch":"recipe_count()","repeat":false}""");
        var first = await TheMonitorAsync(world);

        await MonitorAsync(world, hash, $$"""{"description":"The notes","watch":"cooking_notes(dish='ramen')","repeat":false,"stop":"{{first.Id}}"}""", messageId: "m2");

        (await Store(world).ListAsync("sample", Una)).Should().HaveCount(2).And.OnlyContain(m => m.EndedAt == null);
        LastToolResult(world).Should().Contain($"Set aside: stop ({first.Id} watches something else, and stands)");
    }

    [Fact]
    public async Task A_quoted_time_is_read_as_the_time_it_names()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        var day = world.Harness.Clock.GetUtcNow().AddDays(3);

        await MonitorAsync(world, hash, $$"""{"description":"Hidden Figures","watch":"at '{{day:yyyy-MM-dd}} 08:00'","prompt":"Remind me.","repeat":false}""");

        var made = await TheMonitorAsync(world);
        made.Source.Should().Be(MonitorSources.Clock);
        made.NextAt!.Value.Should().BeCloseTo(new DateTimeOffset(day.Date.AddHours(8), TimeSpan.Zero), TimeSpan.FromHours(14));
    }

    [Fact]
    public async Task A_monitor_past_its_end_looks_once_more_and_fires_when_it_holds()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Down to two","watch":"recipe_count()","until":"holds 2","for":"15m","repeat":false}""");

        world.Recipes.Delete("ramen");
        world.Harness.Clock.Advance(TimeSpan.FromDays(2));
        await PassAsync(world);

        (await TheMonitorAsync(world)).EndedBecause.Should().Be("woke");
    }

    [Fact]
    public async Task A_last_look_that_fails_leaves_it_unknown_whether_it_happened()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Down to two","watch":"recipe_count()","until":"holds 2","for":"15m","repeat":false}""");
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(16));
        var now = world.Harness.Clock.GetUtcNow();
        var book = world.Harness.Services.GetRequiredService<MonitorBook>();

        var poll = (await book.RoundAsync(now, CancellationToken.None)).Polls.Should().ContainSingle().Which;
        await book.AnswerAsync(poll.Plugin, poll.MonitorId, new MonitorRead("The node is down.", true), now, CancellationToken.None);

        var ended = await TheMonitorAsync(world);
        ended.EndedBecause.Should().Be("expired");
        ended.Runs[^1].Detail.Should().Contain("its last look failed (The node is down.), so whether it happened is not known");
    }

    [Fact]
    public async Task An_event_monitor_with_no_for_ends_after_a_week_and_says_so()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"description":"A French recipe","watch":"recipe.added(cuisine='french')","repeat":false}""");

        var made = await TheMonitorAsync(world);
        (made.EndsAt - made.CreatedAt).Should().Be(TimeSpan.FromDays(7));
        LastToolResult(world).Should().Contain("No for was given, so it watches for 7 days");
    }

    [Fact]
    public void A_wake_on_any_change_sets_the_changed_lines_apart_and_asks_for_what_the_quote_shows()
    {
        var text = MonitorBook.WakeText(
            Polled(MonitorConditions.Change) with { Prompt = "A player has joined." }, "the result of events changed",
            "2 events\nSam joined\nstarted", expired: false, previous: "1 event\nstarted");

        text.Should().Contain("<quoted source=\"tool events, what changed: + is new, - is gone\">\n+ 2 events\n+ Sam joined\n- 1 event\n</quoted>")
            .And.Contain("Your note for this, written before it happened: A player has joined.\nTell the person what the quote shows, with its names and figures")
            .And.NotContain("meant to do");
    }

    [Fact]
    public void A_wake_whose_quote_is_cut_before_the_match_shows_the_line_that_matched()
    {
        var text = MonitorBook.WakeText(
            Polled(MonitorConditions.Match) with { Matches = "ready" }, "it matches", new string('x', 5000) + "\nserver ready", expired: false);

        text.Should().Contain("the line that matched\">\nserver ready\n</quoted>");
    }

    [Fact]
    public void A_reminders_wake_is_said_and_not_done()
    {
        var text = MonitorBook.WakeText(
            Polled(MonitorConditions.Match) with { Source = MonitorSources.Clock, Prompt = "Restart the server." }, "its time came", null, expired: false);

        text.Should().EndWith("Restart the server.\nIf that is something to remind them of, tell them; do not do it for them.\n"
            + "This monitor has ended. If what it waits for has not happened yet and you tell the person you will keep watching, make a new monitor first: nothing else brings you back.");
    }

    [Fact]
    public void A_reminder_with_no_note_is_said_from_the_persons_words()
    {
        var text = MonitorBook.WakeText(
            Polled(MonitorConditions.Match) with { Source = MonitorSources.Clock, Asked = "Remind me to restart the server." }, "its time came", null, expired: false);

        text.Should().Contain("\"Remind me to restart the server.\"\nIf that is something to remind them of, tell them; do not do it for them.");
    }

    [Fact]
    public async Task A_monitor_of_another_conversation_is_in_the_reminder_and_stopped_from_here()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Two left","watch":"recipe_count()","until":"holds 2","repeat":false}""");
        var made = await TheMonitorAsync(world);

        world.Harness.Scheduler.Enqueue(
            Steps.Call((MonitorTool.Name, $$"""{"watch":"","description":"Stop it","stop":"{{made.Id}}"}""")), Steps.Say("Stopped."));
        await using (var stream = await world.Harness.OpenTurnAsync(hash, "m2", "what are you watching?", "c2", agent: "sample"))
            await stream.EndedAsync();

        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain($"{made.Id}: Two left").And.Contain("; in another conversation)");
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("stopped by the assistant");
    }

    // What the model was last woken with.
    private static string LastWake(McpWorld world) =>
        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;

    // Time passes, the monitors run once, and the wake they hold is answered with this reply.
    private static async Task WakeAsync(McpWorld world, TimeSpan after, string reply)
    {
        var before = world.Harness.Scheduler.Requests.Count;
        world.Harness.Scheduler.Enqueue(Steps.Say(reply));
        world.Harness.Clock.Advance(after);
        await PassAsync(world);
        await StartWorkAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 1);
    }

    // The monitor's record once it meets this; it is read when the harness says it changed.
    private static async Task<MonitorRecord> UntilAsync(McpWorld world, Func<MonitorRecord, bool> met)
    {
        var book = world.Harness.Services.GetRequiredService<MonitorBook>();
        using var changed = new SemaphoreSlim(0);
        void Signal() => changed.Release();
        book.Changed += Signal;
        try
        {
            while (true)
            {
                if (await TheMonitorAsync(world) is var record && met(record))
                    return record;
                await changed.WaitAsync(CancellationToken.None);
            }
        }
        finally
        {
            book.Changed -= Signal;
        }
    }

    [Fact]
    public async Task A_change_with_nothing_to_tell_is_one_wake_and_the_time_running_out_after_it_is_told()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Down to one recipe","watch":"recipe_count()","for":"1h","repeat":false}""");

        world.Recipes.Delete("ramen");
        await WakeAsync(world, TimeSpan.FromMinutes(10), SilentReply.Marker);
        LastWake(world).Should().Contain(SilentReply.Note);
        var on = await UntilAsync(world, m => m.EndedAt is null && m.Runs.Count > 0);
        on.Runs.Should().ContainSingle("it woke the conversation once").Which.Outcome.Should().Be(MonitorOutcomes.Woke);

        await WakeAsync(world, TimeSpan.FromHours(2), "It never got down to one; two are left.");

        LastWake(world).Should().Contain("ended without firing").And.Contain("what changed was not what it waited for")
            .And.Contain("The book holds 2 recipes.").And.NotContain(SilentReply.Note);
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("expired");
    }

    [Fact]
    public async Task A_change_found_by_the_last_look_is_told_as_the_time_running_out()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Down to one recipe","watch":"recipe_count()","for":"1h","repeat":false}""");

        world.Recipes.Delete("ramen");
        await WakeAsync(world, TimeSpan.FromDays(2), "Two are left.");

        LastWake(world).Should().Contain("ended because its time ran out").And.Contain("+ The book holds 2 recipes.").And.NotContain("It fires on any change").And.NotContain(SilentReply.Note);
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("expired");
    }

    [Fact]
    public async Task Every_wake_of_a_monitor_has_an_id_of_its_own_however_many_there_are()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Any recipe","watch":"recipe_count()","repeat":true,"for":"7d"}""");
        var made = await TheMonitorAsync(world);
        var book = world.Harness.Services.GetRequiredService<MonitorBook>();

        for (var n = 0; n < 25; n++)
            await book.AnswerAsync("sample", made.Id, new MonitorRead($"Result {(char)('a' + n)}", false), world.Harness.Clock.GetUtcNow(), CancellationToken.None);

        (await TheMonitorAsync(world)).Wakes.Should().Be(25);
        world.Harness.Services.GetRequiredService<LocalHarness>().InboxOf("sample", Una, "c1").Inputs.Select(i => i.MessageId)
            .Should().OnlyHaveUniqueItems().And.HaveCount(25);
    }

    [Theory]
    [InlineData("A timer is running: Potatoes, 20 minutes left.", "A timer is running: Potatoes, 19 minutes left.", false)]
    [InlineData("running (up less than a minute)", "running (up 1 minute)", false)]
    [InlineData("1 hour 2 minutes left", "59 minutes left", false)]
    [InlineData("A timer is running: Potatoes, 1 minute left.", "A timer has ended: Potatoes.", true)]
    [InlineData("3 left to buy", "1 left to buy", true)]
    [InlineData("4 days planned", "5 dinners planned", true)]
    public async Task A_length_of_time_that_counts_by_itself_is_no_change(string first, string then, bool wakes)
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"It happens","watch":"recipe_count()","repeat":true,"for":"1h"}""");
        var made = await TheMonitorAsync(world);
        await Store(world).SaveAsync(made with { LastResult = first });

        await world.Harness.Services.GetRequiredService<MonitorBook>()
            .AnswerAsync("sample", made.Id, new MonitorRead(then, false), world.Harness.Clock.GetUtcNow(), CancellationToken.None);

        (await TheMonitorAsync(world)).Wakes.Should().Be(wakes ? 1 : 0);
    }

    private static MonitorRecord Polled(string on) => new()
    {
        Id = "m_1", Plugin = "sample", Subject = Una, DisplayName = "Una", ConversationId = "c1", Zone = "UTC", Description = "someone joins",
        Prompt = "", Source = MonitorSources.Poll, Target = "events", On = on, Arguments = default, CreatedAt = DateTimeOffset.UnixEpoch, Once = true,
    };

    [Fact]
    public async Task A_length_with_nothing_to_watch_is_a_reminder_after_it()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        await MonitorAsync(world, hash, """{"watch":"","description":"Check the oven","for":"2h","prompt":"Remind me about the oven."}""");

        var made = await TheMonitorAsync(world);
        (made.Source, made.ClockKind, made.NextAt).Should().Be((MonitorSources.Clock, ClockKinds.Once, made.CreatedAt.AddHours(2)));
    }

    [Theory]
    [InlineData("time()")]
    [InlineData("time")]
    public async Task A_clock_that_names_no_time_with_a_length_is_a_reminder_after_it(string watch)
    {
        await using var world = World();
        var hash = await world.ReadyAsync();

        // As the 12B model wrote it for "remind me in 2 minutes" and "in 2 hours".
        await MonitorAsync(world, hash, $$"""{"description":"Look at the backups","for":"2m","repeat":false,"prompt":"Look at the backups.","watch":"{{watch}}"}""");

        var made = await TheMonitorAsync(world);
        (made.Source, made.ClockKind, made.NextAt).Should().Be((MonitorSources.Clock, ClockKinds.Once, made.CreatedAt.AddMinutes(2)));
        LastToolResult(world).Should().Contain($"Set aside: watch ({watch}), which names no time");
    }

    [Fact]
    public async Task What_a_tool_says_is_under_way_is_watched_until_it_ought_to_be_over()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        world.Recipes.Copying = TimeSpan.FromHours(1);

        await MonitorAsync(world, hash, """{"description":"The copying is done","watch":"recipe_count()","repeat":false}""");

        var made = await TheMonitorAsync(world);
        (made.EndsAt - made.CreatedAt).Should().Be(TimeSpan.FromHours(1));
        LastToolResult(world).Should().Contain("No for was given, so it watches for 1 hour and then ends");
    }

    [Fact]
    public async Task A_length_the_call_gives_holds_whatever_the_tool_says()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        world.Recipes.Copying = TimeSpan.FromHours(1);

        await MonitorAsync(world, hash, """{"description":"The copying is done","watch":"recipe_count()","for":"3h","repeat":false}""");

        var made = await TheMonitorAsync(world);
        (made.EndsAt - made.CreatedAt).Should().Be(TimeSpan.FromHours(3));
    }

    [Fact]
    public async Task Stop_with_a_monitors_id_ends_it_and_nothing_wakes_the_conversation_after()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await MonitorAsync(world, hash, """{"description":"Two left","watch":"recipe_count()","until":"holds 2","repeat":false}""");
        var made = await TheMonitorAsync(world);

        await MonitorAsync(world, hash, $$"""{"watch":"","description":"Stop it","stop":"{{made.Id}}"}""", "m2");
        world.Recipes.Delete("ramen");
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);

        var stopped = await TheMonitorAsync(world);
        stopped.EndedBecause.Should().Be("stopped by the assistant");
        stopped.Checks.Should().Be(1, "a stopped monitor is not polled");
    }

    [Theory]
    [InlineData("""{"description":"Two left","watch":"recipe_count()","until":"holds 2","repeat":false}""")]
    [InlineData("""{"description":"Restart reminder","watch":"in 1m","prompt":"Remind me to restart it.","repeat":false}""")]
    public async Task What_a_deleted_conversation_watched_for_ends_with_it(string monitor)
    {
        await using var world = World();
        await MonitorAsync(world, await world.ReadyAsync(), monitor);

        await DeleteAsync(world);
        world.Recipes.Delete("ramen");
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await PassAsync(world);

        (await TheMonitorAsync(world)).EndedBecause.Should().Be(MonitorBook.StoppedByThePerson);
        await StaysDeletedAsync(world);
    }

    [Fact]
    public async Task A_wake_that_waits_goes_with_its_deleted_conversation()
    {
        await using var world = World();
        await MonitorAsync(world, await world.ReadyAsync(), """{"description":"Restart reminder","watch":"in 1m","repeat":false}""");
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await PassAsync(world);

        await DeleteAsync(world);

        await StaysDeletedAsync(world);
    }

    [Fact]
    public async Task A_turn_that_runs_ends_with_its_deleted_conversation()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Harness.Scheduler.Enqueue(Steps.Hang(cancelled));
        await using var stream = await world.Harness.OpenTurnAsync(hash, agent: "sample");
        await world.Harness.Scheduler.WaitForRequestsAsync(1);

        await DeleteAsync(world);

        cancelled.Task.IsCompleted.Should().BeTrue("nobody reads its answer");
        await StaysDeletedAsync(world);
    }

    private static async Task DeleteAsync(McpWorld world)
    {
        await world.Harness.DeleteConversationAsync(Una, "c1", "sample");
    }

    // Nothing waits for the conversation, so nothing asks the model again, and it is not back in the person's list.
    private static async Task StaysDeletedAsync(McpWorld world)
    {
        var asked = world.Harness.Scheduler.Requests.Count;
        await StartWorkAsync(world);
        await world.Harness.Services.GetRequiredService<TurnManager>().TurnsIdleAsync();
        world.Harness.Scheduler.Requests.Count.Should().Be(asked);
        using var client = world.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!.Conversations.Should().BeEmpty();
    }

    [Fact]
    public async Task The_person_lists_and_stops_a_monitor_and_their_surfaces_follow_it_as_it_runs()
    {
        await using var world = World();
        var hash = await world.ReadyAsync();
        await using var follower = await world.FollowAsync(Una);
        await MonitorAsync(world, hash, """{"description":"Down to two","watch":"recipe_count()","until":"holds 2 recipes","repeat":false}""");

        var made = (await follower.HappenedAsync<MonitorsUpdatedEvent>());
        made.ConversationId.Should().Be("c1");
        using var client = world.Client();
        var listed = (await client.GetFromJsonAsync($"/people/{Una}/conversations/c1/monitors", AgentContractsJsonContext.Default.MonitorList))!.Monitors.Single();
        listed.Should().Match<MonitorInfo>(m => m.Source == "poll" && m.Target == "recipe_count" && m.Until == "holds 2 recipes"
            && m.On == "match" && m.EndedAt == null && m.LastCheck != null && m.LastCheck.Saw == "The book holds 3 recipes." && !m.LastCheck.Failed);

        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await PassAsync(world);
        // Handing the poll out is a change too; the look's answer follows it.
        var checks = 0;
        while (checks < 2)
            checks = (await follower.HappenedAsync<MonitorsUpdatedEvent>()).Monitors[0].Checks;
        checks.Should().Be(2, "a look the poll made reaches the person's surfaces");

        (await client.DeleteAsync($"/people/{Una}/monitors/{listed.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/people/{Una}/monitors/{listed.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it no longer stands");
        var mine = (await client.GetFromJsonAsync($"/people/{Una}/monitors", AgentContractsJsonContext.Default.MonitorList))!.Monitors;
        mine.Single().EndedBecause.Should().Be(MonitorBook.StoppedByThePerson);

        world.Harness.Clock.Advance(MonitorBook.EndedListedFor + TimeSpan.FromMinutes(1));
        (await client.GetFromJsonAsync($"/people/{Una}/monitors", AgentContractsJsonContext.Default.MonitorList))!.Monitors
            .Should().BeEmpty("an ended monitor is listed for a day");
    }
}
