extern alias Sample;

using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Work a tool began that goes on after its call: followed without the model or an ask, told in one wake however many parts of it
/// ended, read as it stands when the wake's turn starts, put beside the person's messages, and left alone once it is stopped.
/// Time is the fixture's clock, and a look runs when a test runs one.
/// </summary>
public class McpWorkTests
{
    private const string Una = McpWorld.Subject;

    /// <summary>The model lends the card when a test says so, and a person's turn brings it back.</summary>
    private sealed class LentModel : IBackendPresence
    {
        private bool _present = true;
        public int Reclaimed { get; private set; }
        public List<bool> Used { get; } = [];
        public bool Present => _present;
        public DateTimeOffset? CameBackAt => null;
        public event Action? Quiet { add { } remove { } }
        public event Action? Returned;

        public void Lend() => _present = false;

        public void GiveBack()
        {
            _present = true;
            Returned?.Invoke();
        }

        public Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
        {
            if (!_present)
            {
                Reclaimed++;
                _present = true;
            }

            return AlwaysPresent.Instance.EnterAsync(cancellationToken);
        }

        public IDisposable? TryEnter() => _present ? AlwaysPresent.Instance.TryEnter() : null;

        public Task<IDisposable> AttendAsync(bool used, Action? preparing = null, CancellationToken cancellationToken = default)
        {
            Used.Add(used);
            return EnterAsync(cancellationToken);
        }
    }

    private static TurnManager Turns(McpWorld world) => world.Harness.Services.GetRequiredService<TurnManager>();

    private static async Task<MonitorRecord> FollowedAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<IMonitorStore>().ListAsync("sample", Una)).Single(m => m.Source == MonitorSources.Work);

    private static int Asked(McpWorld world) => world.Harness.Scheduler.Requests.Count;

    private static string LastUser(McpWorld world) => world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;

    private static IReadOnlyList<PendingInput> Inbox(McpWorld world) => Turns(world).InboxOf("sample", Una, "c1");

    // The person asks, the model starts reading these books in one import, and the turn ends.
    private static async Task ImportAsync(McpWorld world, string hash, params string[] books)
    {
        world.Harness.Scheduler.Enqueue(Steps.Call([.. books.Select(b => ("import_recipes", $$"""{"import":"i1","book":"{{b}}"}"""))]), Steps.Say("Reading them."));
        await SayAsync(world, hash, "read my books", reply: null, "m1");
    }

    private static async Task SayAsync(McpWorld world, string hash, string prompt, string? reply, string messageId)
    {
        if (reply is not null)
            world.Harness.Scheduler.Enqueue(Steps.Say(reply));
        await using (var stream = await world.Harness.OpenTurnAsync(hash, messageId, prompt, "c1", agent: "sample"))
            await stream.ReadToEndAsync();
        await Turns(world).TurnsIdleAsync();
    }

    // Time passes and the followed work is looked at once; no turn is started.
    private static Task LookAsync(McpWorld world)
    {
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        return world.Harness.Services.GetRequiredService<MonitorDriver>().PassAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);
    }

    // The harness starts what waits, and every turn it started ends.
    private static async Task StartWaitingAsync(McpWorld world)
    {
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await Turns(world).TurnsIdleAsync();
    }

    private static async Task WakeAsync(McpWorld world, params ModelStep[] steps)
    {
        world.Harness.Scheduler.Enqueue(steps);
        await LookAsync(world);
        await StartWaitingAsync(world);
    }

    // ---- following ----------------------------------------------------------------------------

    [Fact]
    public async Task Work_a_call_began_is_followed_once_without_an_ask_and_the_model_is_told_so()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();

        await ImportAsync(world, hash, "soups", "breads");

        var followed = await FollowedAsync(world);
        (followed.Target, followed.Description, followed.EndedAt).Should().Be(("import_standing", "Import i1", null));
        var results = world.Harness.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        results.Should().HaveCount(2);
        results.Count(r => r.Contains("You are woken here")).Should().Be(1, "it is said once for one piece of work");
        world.Harness.Scheduler.Requests.SelectMany(r => r.Tools ?? []).Select(t => t.Tool.Name).Should().NotContain("import_standing");
    }

    [Fact]
    public async Task A_promise_to_report_is_backed_by_followed_work()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("import_recipes", """{"import":"i1","book":"soups"}""")), Steps.Say("I'll let you know when it's ready."));

        await SayAsync(world, hash, "read my soups", reply: null, "m1");

        Asked(world).Should().Be(2, "the reply is not sent back for a monitor to be made");
    }

    [Fact]
    public async Task Nothing_wakes_the_conversation_while_nothing_has_ended()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");

        await LookAsync(world);

        Inbox(world).Should().BeEmpty();
        (await FollowedAsync(world)).Checks.Should().Be(1);
    }

    [Fact]
    public async Task Followed_work_takes_no_place_among_the_monitors_the_model_makes()
    {
        await using var world = new McpWorld(settings: new Dictionary<string, string?> { ["Harness:Monitor:MaxWorkPerPerson"] = "1" });
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");

        world.Harness.Scheduler.Enqueue(Steps.Call(("import_recipes", """{"import":"i2","book":"stews"}""")), Steps.Say("Reading it."));
        await SayAsync(world, hash, "and the stews", reply: null, "m2");

        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain("you are NOT woken");
        LastUser(world).Should().NotContain("Monitors standing");
        (await FollowedAsync(world)).Description.Should().Be("Import i1");
    }

    // ---- waking -------------------------------------------------------------------------------

    [Fact]
    public async Task Parts_that_end_close_together_are_told_in_one_wake_that_shows_the_whole_work()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads", "stews");
        var before = Asked(world);
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);
        world.Recipes.EndBook("i1", "breads");
        await LookAsync(world);

        world.Harness.Scheduler.Enqueue(Steps.Say("[SILENT]"));
        await StartWaitingAsync(world);

        Asked(world).Should().Be(before + 1);
        LastUser(world).Should().Contain("<quoted source=\"Import i1\">")
            .And.Contain("soups: read (just ended)").And.Contain("breads: read (just ended)", "it ended after the wake was held").And.Contain("stews: being read");
        LastUser(world).Should().Contain("reply with exactly [SILENT]", "a part that ended well may be left unsaid");
        await LookAsync(world);
        Inbox(world).Should().BeEmpty("both ends are told");
    }

    [Fact]
    public async Task What_ends_while_a_turn_runs_is_told_after_it_together()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads", "stews");
        var gate = new TaskCompletionSource();
        world.Harness.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Hello."));
        var before = Asked(world);
        await using var stream = await world.Harness.OpenTurnAsync(hash, "m2", "hello", "c1", agent: "sample");
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 1);

        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);
        world.Recipes.EndBook("i1", "breads");
        await LookAsync(world);
        Inbox(world).Should().BeEmpty();
        gate.SetResult();
        await stream.ReadToEndAsync();
        await Turns(world).TurnsIdleAsync();
        await WakeAsync(world, Steps.Say("[SILENT]"));

        Asked(world).Should().Be(before + 2);
        LastUser(world).Should().Contain("soups: read (just ended)").And.Contain("breads: read (just ended)");
    }

    [Fact]
    public async Task The_end_of_the_work_and_a_part_that_failed_are_to_be_told_and_the_follower_ends_with_the_work()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");
        world.Recipes.EndBook("i1", "soups", failed: true);

        await WakeAsync(world, Steps.Say("The soups could not be read."));

        LastUser(world).Should().Contain("the file is damaged (just ended)").And.Contain("Tell the person").And.NotContain("[SILENT]");
        (await FollowedAsync(world)).EndedAt.Should().BeNull("the breads are still being read");

        world.Recipes.EndBook("i1", "breads");
        await WakeAsync(world, Steps.Say("The breads are in."));

        LastUser(world).Should().Contain("breads: read (just ended)").And.NotContain("damaged (just ended)");
        (await FollowedAsync(world)).EndedBecause.Should().Be("over");
    }

    [Fact]
    public async Task Work_the_person_stopped_wakes_nobody_not_even_a_wake_that_waits_already()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);
        Inbox(world).Should().ContainSingle().Which.Source!.Kind.Should().Be(InputSources.Work);
        var before = Asked(world);

        world.Recipes.ImportOf("i1")!.Stopped = true;
        await StartWaitingAsync(world);

        Asked(world).Should().Be(before);
        Inbox(world).Should().BeEmpty();
        (await FollowedAsync(world)).EndedBecause.Should().Be("over");
    }

    [Fact]
    public async Task A_step_added_to_work_that_was_over_is_followed_on()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");
        world.Recipes.EndBook("i1", "soups");
        // The wake for the end adds a book to the same import, so the work is not over with that turn.
        await WakeAsync(world, Steps.Call(("import_recipes", """{"import":"i1","book":"breads"}""")), Steps.Say("Reading the breads too."));
        (await FollowedAsync(world)).EndedAt.Should().BeNull();

        world.Recipes.EndBook("i1", "breads");
        await WakeAsync(world, Steps.Say("Both are in."));
        LastUser(world).Should().Contain("breads: read (just ended)").And.NotContain("soups: read (just ended)");
        (await FollowedAsync(world)).EndedAt.Should().NotBeNull();

        world.Harness.Scheduler.Enqueue(Steps.Call(("import_recipes", """{"import":"i1","book":"stews"}""")), Steps.Say("Reading the stews."));
        await SayAsync(world, hash, "the stews as well", reply: null, "m2");
        (await FollowedAsync(world)).EndedAt.Should().BeNull("work that ended goes on with a new call");
    }

    [Fact]
    public async Task A_wake_whose_turn_failed_is_told_again()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");
        world.Recipes.EndBook("i1", "soups");
        await WakeAsync(world, Steps.Fail("the model fell over"));
        (await FollowedAsync(world)).Should().Match<MonitorRecord>(m => m.EndedAt == null && m.Shown == null && m.Untold == 1);

        await WakeAsync(world, Steps.Say("The soups are in."));

        LastUser(world).Should().Contain("soups: read (just ended)");
        (await FollowedAsync(world)).EndedBecause.Should().Be("over");
    }

    [Fact]
    public async Task News_outlives_a_restart_of_the_harness()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);

        await using var again = new McpWorld(world);
        await again.ReadyAsync();
        again.Harness.Scheduler.Enqueue(Steps.Say("The soups are in."));
        await StartWaitingAsync(again);

        LastUser(again).Should().Contain("soups: read (just ended)");
        (await FollowedAsync(again)).EndedBecause.Should().Be("over");
    }

    [Fact]
    public async Task Work_that_goes_by_another_name_now_is_told_under_it()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");

        world.Recipes.NameImport("i1", "Grandmother's books");
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);
        Inbox(world).Should().ContainSingle().Which.Source!.Title.Should().Be("Grandmother's books");

        world.Recipes.NameImport("i1", "The family's books");
        await SayAsync(world, hash, "is it ready?", "Not yet.", "m2");
        LastUser(world).Should().Contain("The family's books").And.NotContain("Grandmother's books");
    }

    // ---- the person ---------------------------------------------------------------------------

    [Fact]
    public async Task How_the_work_stands_is_beside_the_persons_message_and_what_it_shows_wakes_nobody_after()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");

        await SayAsync(world, hash, "is it ready?", "Not yet.", "m2");
        LastUser(world).Should().Contain("How the work you started").And.Contain("soups: being read").And.NotContain("has not heard it");

        world.Recipes.EndBook("i1", "soups");
        world.Recipes.EndBook("i1", "breads");
        await LookAsync(world);
        await SayAsync(world, hash, "and now?", "Yes, both are in.", "m3");
        LastUser(world).Should().Contain("breads: read (just ended)").And.Contain("the person has not heard it from you");

        var before = Asked(world);
        await StartWaitingAsync(world);
        await LookAsync(world);
        await StartWaitingAsync(world);
        Asked(world).Should().Be(before, "the person was answered from it");
        (await FollowedAsync(world)).EndedBecause.Should().Be("over");

        await SayAsync(world, hash, "sure?", "Yes.", "m4");
        LastUser(world).Should().Contain("How the work you started").And.Contain("breads: read");

        world.Recipes.DeleteImport("i1");
        await SayAsync(world, hash, "thanks", "Good.", "m5");
        LastUser(world).Should().NotContain("How the work you started", "what is gone is not told from a copy");
    }

    [Fact]
    public async Task A_wakes_end_is_owed_to_nobody_and_a_call_in_it_asks_the_person_and_waits()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await using var follower = await SseStream.OpenAsync(world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));
        await ImportAsync(world, hash, "soups");
        world.Recipes.EndBook("i1", "soups");
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("The soups are in, and the ramen is gone."));
        await LookAsync(world);
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

        var asked = (await follower.UntilAsync(FrameTypes.PermissionAsked)).Found;
        using var client = world.Client();
        (await client.PostAsync(
            HarnessRoutes.PermissionReply(Una, asked.Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
            JsonContent.Create(new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await Turns(world).TurnsIdleAsync();

        world.Recipes.Find("ramen").Should().BeNull("a run nobody started may not delete, but this one goes on with what the person asked for");
        (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), AgentContractsJsonContext.Default.NoticeList))!.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wake_the_person_cancels_is_told_and_what_comes_after_still_wakes()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);

        Turns(world).CancelInput("sample", Una, "c1", Inbox(world).Single().InputId).Should().BeTrue();
        await Turns(world).TurnsIdleAsync();
        await LookAsync(world);

        Inbox(world).Should().BeEmpty();
        world.Recipes.EndBook("i1", "breads");
        await WakeAsync(world, Steps.Say("All of it is in."));
        LastUser(world).Should().Contain("breads: read (just ended)").And.NotContain("soups: read (just ended)");
    }

    [Fact]
    public async Task A_hidden_conversation_follows_nothing()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups");

        await world.Harness.Services.GetRequiredService<LocalHarness>().DeleteConversationAsync("sample", Una, "c1", CancellationToken.None);

        (await FollowedAsync(world)).EndedAt.Should().NotBeNull();
    }

    // ---- the card -----------------------------------------------------------------------------

    [Fact]
    public async Task While_the_card_is_lent_a_wake_waits_and_a_persons_message_does_not()
    {
        var model = new LentModel();
        await using var world = new McpWorld(harnessServices: services =>
        {
            services.RemoveAll<IBackendPresence>();
            services.AddSingleton<IBackendPresence>(model);
        });
        var hash = await world.ReadyAsync();
        await ImportAsync(world, hash, "soups", "breads");
        world.Recipes.EndBook("i1", "soups");
        await LookAsync(world);
        var before = Asked(world);

        model.Lend();
        await StartWaitingAsync(world);
        Asked(world).Should().Be(before);
        Turns(world).OpenTurns("sample").Should().BeEmpty("what waits holds no turn");
        Inbox(world).Should().ContainSingle("it is not lost");
        model.Reclaimed.Should().Be(0);

        model.GiveBack();
        world.Harness.Scheduler.Enqueue(Steps.Say("[SILENT]"));
        await StartWaitingAsync(world);
        Asked(world).Should().Be(before + 1);

        model.Lend();
        await SayAsync(world, hash, "hello", "Hello.", "m2");
        model.Reclaimed.Should().Be(1);
        model.Used.Should().Equal([true, false, true], "only a turn a person started counts as use");
    }
}
