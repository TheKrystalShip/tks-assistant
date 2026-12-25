extern alias Sample;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The occurrences an event monitor finds in one read are one wake, and a wake that still waits takes those of the next read. A
/// monitor that ends at its first match wakes for that one alone.
/// </summary>
public class MonitorEventTests
{
    private const string Una = McpWorld.Subject;

    private static InboxStore Inbox(McpWorld world) => world.Harness.Services.GetRequiredService<InboxStore>();

    private static async Task<MonitorRecord> TheMonitorAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<IMonitorStore>().ListAsync("sample", Una)).Single();

    // The next look at the server, after the least time between two.
    private static async Task LookAsync(McpWorld world)
    {
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.Harness.Services.GetRequiredService<MonitorDriver>().PassAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);
    }

    private static async Task WatchAsync(McpWorld world, bool repeat)
    {
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("monitor", $$"""{"description":"New recipes","watch":"recipe_added()","repeat":{{(repeat ? "true" : "false")}}}""")), Steps.Say("I will."));
        await using var stream = await world.OpenTurnAsync(hash, "m1", "tell me about new recipes");
        while (await stream.NextAsync() is { } frame)
            if (frame.Type == FrameTypes.PermissionAsked)
            {
                using var client = world.Client();
                var request = frame.Data.GetProperty("request").GetProperty("requestId").GetString()!;
                var turn = world.Harness.Services.GetRequiredService<TurnManager>().OpenTurns("sample").Single().Id;
                (await client.PostAsync(
                        HarnessRoutes.PermissionReply(Una, turn, request),
                        System.Net.Http.Json.JsonContent.Create(
                            new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost)))
                    .IsSuccessStatusCode.Should().BeTrue();
            }
        await world.Harness.Services.GetRequiredService<LocalHarness>().TurnsIdleAsync();
    }

    private static void Add(McpWorld world, params string[] titles)
    {
        foreach (var title in titles)
            world.Recipes.Add(new Recipe(title.ToLowerInvariant(), title, "french"));
    }

    // As a surface parts the wake's first quote.
    private static string[] Occurrences(string text) =>
        text[(text.IndexOf(">\n", StringComparison.Ordinal) + 2)..text.IndexOf("\n</quoted>", StringComparison.Ordinal)].Split("\n\n");

    private static int Blocks(string text) => text.Split("<quoted ").Length - 1;

    [Fact]
    public async Task The_events_of_one_look_are_one_wake_in_one_quote_oldest_first()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);

        Add(world, "Daube", "Tarte", "Soupe");
        await LookAsync(world);

        var wake = Inbox(world).All("sample").Should().ContainSingle().Subject;
        wake.Text.Should().Contain("the event recipe.added happened 3 times from ");
        Blocks(wake.Text).Should().Be(1);
        int[] at = [wake.Text.IndexOf("Daube", StringComparison.Ordinal), wake.Text.IndexOf("Tarte", StringComparison.Ordinal), wake.Text.IndexOf("Soupe", StringComparison.Ordinal)];
        at.Should().BeInAscendingOrder().And.NotContain(-1);
        var monitor = await TheMonitorAsync(world);
        (monitor.Wakes, monitor.EndedAt).Should().Be((1, null));
        (wake.Source!.Times, wake.Source.Unread).Should().Be((3, null));
        Occurrences(wake.Text).Should().HaveCount(3).And.OnlyContain(o => o.Contains(": {"));
    }

    [Fact]
    public async Task One_event_is_quoted_as_the_server_reported_it()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);

        Add(world, "Daube");
        await LookAsync(world);

        var wake = Inbox(world).All("sample").Single();
        wake.Text.Should().Contain("the event recipe.added happened at ").And.Contain("<quoted source=\"event recipe.added\">\n{");
        (wake.Source!.Times, wake.Source.Unread).Should().Be((null, null));
    }

    [Fact]
    public async Task A_burst_over_two_looks_is_one_turn()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);
        var before = world.Harness.Scheduler.Requests.Count;

        Add(world, "Daube", "Tarte");
        await LookAsync(world);
        Inbox(world).All("sample").Single().Source!.Times.Should().Be(2);
        Add(world, "Soupe");
        await LookAsync(world);
        await LookAsync(world);

        var wake = Inbox(world).All("sample").Should().ContainSingle().Subject;
        Blocks(wake.Text).Should().Be(1);
        wake.Source!.Times.Should().Be(3);
        var monitor = await TheMonitorAsync(world);
        monitor.Wakes.Should().Be(1);
        monitor.Runs.Should().ContainSingle().Which.Detail.Should().Contain("happened 3 times");

        world.Harness.Scheduler.Enqueue(Steps.Say("Three recipes."));
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 1);
        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("Daube").And.Contain("Tarte").And.Contain("Soupe");
        Inbox(world).All("sample").Should().BeEmpty();
        await world.Harness.Services.GetRequiredService<LocalHarness>().TurnsIdleAsync();
        var history = await world.Harness.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync("sample", Una, "c1", world.Harness.Clock.GetUtcNow(), CancellationToken.None);
        history.Value!.Entries.Last(e => e.Turn is not null).Turn!.Source!.Times.Should().Be(3, "a reload shows what the wake showed");
    }

    [Fact]
    public async Task What_a_wake_has_no_room_for_is_counted_beside_its_quote()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);

        Add(world, [.. Enumerable.Range(0, 30).Select(i => $"Dish {i} " + new string('x', 300))]);
        await LookAsync(world);

        var wake = Inbox(world).All("sample").Single();
        wake.Source!.Times.Should().Be(30);
        var unread = wake.Source.Unread.Should().NotBeNull().And.Subject!.Value;
        Occurrences(wake.Text).Should().HaveCount(30 - unread);
        wake.Text.Should().Contain($"</quoted>\nAnd {unread} more after those, which are counted and not quoted.");
    }

    [Fact]
    public async Task What_comes_once_the_wake_is_being_told_is_a_wake_of_its_own()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);
        var before = world.Harness.Scheduler.Requests.Count;
        Add(world, "Daube");
        await LookAsync(world);
        var gate = new TaskCompletionSource();
        world.Harness.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "A daube."));
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await world.Harness.Scheduler.WaitForRequestsAsync(before + 1);

        Add(world, "Tarte");
        await LookAsync(world);

        Inbox(world).All("sample").Should().ContainSingle().Which.Text.Should().Contain("Tarte").And.NotContain("Daube");
        (await TheMonitorAsync(world)).Wakes.Should().Be(2);
        gate.SetResult();
    }

    [Fact]
    public async Task A_monitor_that_ends_at_its_first_match_wakes_for_that_one_alone()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: false);

        Add(world, "Daube", "Tarte");
        await LookAsync(world);

        Inbox(world).All("sample").Should().ContainSingle().Which.Text.Should().Contain("Daube").And.NotContain("Tarte");
        (await TheMonitorAsync(world)).EndedBecause.Should().Be("woke");
    }

    [Fact]
    public async Task A_wake_that_changed_since_it_was_read_is_not_taken_as_it_was()
    {
        await using var world = new McpWorld();
        await WatchAsync(world, repeat: true);
        Add(world, "Daube");
        await LookAsync(world);
        var read = Inbox(world).All("sample");
        Add(world, "Tarte");
        await LookAsync(world);

        Inbox(world).Take("sample", read).Should().BeFalse("a turn that started on it would never tell the second");

        Inbox(world).Take("sample", Inbox(world).All("sample")).Should().BeTrue();
    }

    // ---- how much a wake quotes -----------------------------------------------------------------

    private static readonly DateTimeOffset Noon = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<QuotedEvent> Events(int count, int length = 90) =>
        [.. Enumerable.Range(0, count).Select(i => new QuotedEvent(Noon.AddMinutes(i), $"{{\"n\":{i},\"pad\":\"{new string('x', length)}\"}}"))];

    private static EventWake Wake(IReadOnlyList<QuotedEvent> events) =>
        EventQuotes.Join(new EventWake("w", [], 0, Noon), events, TimeZoneInfo.Utc);

    [Fact]
    public void A_wake_quotes_as_many_as_it_has_room_for_and_counts_the_rest()
    {
        var wake = Wake(Events(50));

        var (why, quoted) = EventQuotes.Of(wake, "player.joined", TimeZoneInfo.Utc);

        quoted.Length.Should().BeLessThanOrEqualTo(MonitorRecord.ResultChars);
        var shown = quoted.Split("\n\n");
        shown[0].Should().StartWith("Fri 9 Oct 12:00: {\"n\":0,");
        shown.Length.Should().BeInRange(20, 49);
        wake.Unread.Should().Be(50 - shown.Length);
        why.Should().Be("the event player.joined happened 50 times from Fri 9 Oct 12:00 to Fri 9 Oct 12:49");
    }

    [Fact]
    public void What_joins_a_wake_that_counts_already_is_counted_too()
    {
        var full = Wake(Events(50));

        var joined = EventQuotes.Join(full, [new QuotedEvent(Noon.AddHours(2), "{}")], TimeZoneInfo.Utc);

        joined.Events.Should().Equal(full.Events, "the shown ones are the oldest, with none left out between");
        joined.Unread.Should().Be(full.Unread + 1);
    }

    [Fact]
    public void An_event_longer_than_a_quote_is_cut_and_the_others_are_counted()
    {
        var wake = Wake(Events(3, length: 9000));

        var (_, quoted) = EventQuotes.Of(wake, "player.joined", TimeZoneInfo.Utc);

        quoted.Should().EndWith("x…").And.NotContain("\n").And.HaveLength(MonitorRecord.ResultChars + 1);
        wake.Unread.Should().Be(2);
    }

    [Fact]
    public void An_empty_line_of_an_event_s_own_does_not_part_it()
    {
        var wake = Wake([new QuotedEvent(Noon, "{\n\n  \"text\": 1,\r\n \t\r\n  \"more\": 2\n}\n"), new QuotedEvent(Noon.AddMinutes(1), "{}")]);

        var (_, quoted) = EventQuotes.Of(wake, "player.joined", TimeZoneInfo.Utc);

        quoted.Should().Be("Fri 9 Oct 12:00: {\n  \"text\": 1,\n  \"more\": 2\n}\n\nFri 9 Oct 12:01: {}");
    }
}
