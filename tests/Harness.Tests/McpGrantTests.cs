extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The person's standing grant: started by the front with the person's live token, kept durably, traded for a product's token
/// one operation at a time, and what depends on it: the person's calls, their schedules, and the work the harness starts
/// itself.
/// </summary>
public class McpGrantTests
{
    private static async Task<HttpResponseMessage> StartAsync(McpWorld world, string subject, string token)
    {
        using var client = world.Harness.Client(HarnessFixture.KgsmKey);
        return await client.PutAsJsonAsync($"/grants/{subject}", new GrantStart { Token = token }, AgentContractsJsonContext.Default.GrantStart);
    }

    [Fact]
    public async Task A_grant_is_started_from_the_persons_live_token_and_read_back_without_the_grant_itself()
    {
        await using var world = new McpWorld();
        using var client = world.Harness.Client(HarnessFixture.KgsmKey);
        (await client.GetFromJsonAsync("/grants/user-1", AgentContractsJsonContext.Default.GrantState))!.Active.Should().BeFalse();

        var started = await StartAsync(world, "user-1", world.Server.PersonToken("user-1"));

        started.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await started.Content.ReadAsStringAsync();
        text.Should().NotContain("refresh-", "a grant is never handed back");
        var state = JsonSerializer.Deserialize(text, AgentContractsJsonContext.Default.GrantState)!;
        (state.Active, state.StartedAt).Should().Be((true, new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero)));
        world.Identity.Starts.Should().Be(1);
        world.Grants.Holds("user-1").Should().BeTrue();
    }

    [Fact]
    public async Task A_token_that_is_not_the_named_persons_starts_nothing()
    {
        await using var world = new McpWorld();

        var started = await StartAsync(world, "user-2", world.Server.PersonToken("user-1"));
        var empty = await StartAsync(world, "user-1", "");

        started.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        world.Identity.Starts.Should().Be(0);
        world.Grants.Holds("user-2").Should().BeFalse();
    }

    [Fact]
    public async Task A_newer_start_replaces_the_older_grant()
    {
        await using var world = new McpWorld();
        await StartAsync(world, "user-1", world.Server.PersonToken("user-1"));
        await StartAsync(world, "user-1", world.Server.PersonToken("user-1"));

        world.Identity.Starts.Should().Be(2);
        (await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None)).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_grant_is_kept_durably_in_a_file_only_its_owner_reads_and_survives_a_restart()
    {
        await using var world = new McpWorld();
        await StartAsync(world, "user-1", world.Server.PersonToken("user-1"));
        var path = Path.Combine(world.Harness.Root, "grants.db");

        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var restarted = new GrantBook(
            new AuthClient(new HttpClient(world.Identity), world.Harness.Services.GetRequiredService<IOptions<AssistantOptions>>()),
            new GrantStore(path), world.Harness.Services.GetRequiredService<IOptions<AssistantOptions>>(),
            world.Harness.Clock, NullLogger<GrantBook>.Instance);
        restarted.Holds("user-1").Should().BeTrue();
        (await restarted.ProductTokenAsync("user-1", "sample", CancellationToken.None)).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_product_token_is_kept_until_shortly_before_it_expires()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();

        var first = await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        var again = await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromSeconds(260));
        var stillKept = await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromSeconds(20));
        await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);

        (again, stillKept).Should().Be((first, first));
        world.Identity.ProductTokens.Should().Be(2, "the token's 300 seconds, less the 30 it is not trusted for, are over after 280");
    }

    [Fact]
    public async Task A_grant_not_renewed_for_a_day_is_renewed_before_it_is_traded_and_the_token_it_replaces_is_spent()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        world.Harness.Clock.Advance(TimeSpan.FromDays(2));

        await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(10));
        await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);

        world.Identity.Renewals.Should().Be(1, "the use after the renewal finds a grant renewed minutes ago");
        world.Grants.Holds("user-1").Should().BeTrue();
    }

    [Fact]
    public async Task Everything_for_one_person_waits_its_turn_so_a_token_is_never_used_twice_at_once()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        world.Grants.Waiting("user-1").Should().Be(0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Identity.Gate = async grant =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var first = world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        await entered.Task;
        // A start, and a trade for another audience, queue behind the exchange that runs.
        var second = world.Grants.ProductTokenAsync("user-1", "another-product", CancellationToken.None);
        var third = world.Grants.StartAsync("user-1", world.Server.PersonToken("user-1"), CancellationToken.None);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (world.Grants.Waiting("user-1") < 2)
        {
            patience.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        world.Identity.MostAtOnce.Should().Be(1);
        world.Identity.ProductTokens.Should().Be(0, "the exchange that runs has not answered");
        second.IsCompleted.Should().BeFalse();
        third.IsCompleted.Should().BeFalse();

        release.SetResult();
        await Task.WhenAll(first, second, third);

        world.Identity.MostAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task Another_persons_operations_do_not_wait_on_theirs()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await world.Grants.StartAsync("user-2", world.Server.PersonToken("user-2"), CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Identity.Gate = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var first = world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        await entered.Task;
        world.Identity.Gate = null;

        (await world.Grants.ProductTokenAsync("user-2", "sample", CancellationToken.None)).Should().NotBeNullOrEmpty();
        first.IsCompleted.Should().BeFalse();

        release.SetResult();
        await first;
    }

    // ---- renewal ------------------------------------------------------------------------------

    private static GrantBook ReopenedGrants(McpWorld world) =>
        new(
            new AuthClient(new HttpClient(world.Identity), world.Harness.Services.GetRequiredService<IOptions<AssistantOptions>>()),
            new GrantStore(Path.Combine(world.Harness.Root, "grants.db")), world.Harness.Services.GetRequiredService<IOptions<AssistantOptions>>(),
            world.Harness.Clock, NullLogger<GrantBook>.Instance);

    [Fact]
    public async Task A_renewed_grant_that_could_not_be_written_is_held_and_never_presented_in_its_spent_form()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var world = new McpWorld();
        await world.ReadyAsync();
        var path = Path.Combine(world.Harness.Root, "grants.db");
        world.Harness.Clock.Advance(TimeSpan.FromDays(2));

        // Connections are pooled with the file open for writing; closing them makes the next one open it as it now is.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        try
        {
            // The provider spends the grant's refresh token and answers the next; the store cannot take it.
            await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
            world.Grants.Unsaved.Should().Equal("user-1");

            // The next use presents the new token, not the spent one: nothing is renewed again and the grant stands.
            world.Harness.Clock.Advance(TimeSpan.FromMinutes(10));
            await world.Grants.ProductTokenAsync("user-1", "another-product", CancellationToken.None);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            foreach (var side in new[] { path + "-wal", path + "-shm" }.Where(File.Exists))
                File.Delete(side);
        }

        world.Identity.Renewals.Should().Be(1);
        world.Grants.Holds("user-1").Should().BeTrue();

        // Once the store takes a write, the grant held is the one it keeps, across a restart.
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(10));
        await world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None);
        world.Grants.Unsaved.Should().BeEmpty();
        (await ReopenedGrants(world).ProductTokenAsync("user-1", "sample", CancellationToken.None)).Should().NotBeNullOrEmpty();
        world.Identity.Renewals.Should().Be(1, "the restarted harness presents the token the first renewal answered");
    }

    [Fact]
    public async Task A_renewal_the_provider_refuses_as_ended_ends_the_grant_so_the_person_is_asked_to_sign_in()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        world.Identity.End("user-1");
        world.Harness.Clock.Advance(TimeSpan.FromDays(2));

        var refused = await Assert.ThrowsAsync<AuthException>(() => world.Grants.ProductTokenAsync("user-1", "sample", CancellationToken.None));

        refused.Failure.Should().Be(AuthFailure.GrantEnded);
        world.Grants.Holds("user-1").Should().BeFalse();
        world.Grants.StateOf("user-1").EndedAt.Should().Be(world.Harness.Clock.GetUtcNow());
        ReopenedGrants(world).Holds("user-1").Should().BeFalse("the end is kept, so a restart does not present the spent token");
    }

    // ---- when a grant ends --------------------------------------------------------------------

    [Fact]
    public async Task A_call_for_a_person_whose_grant_has_ended_is_told_so_in_words_and_nothing_is_done()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Identity.End("user-1");
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Sign in again."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("no longer has access").And.Contain("sign in again");
        world.Recipes.Find("ramen").Should().NotBeNull();
        var state = world.Grants.StateOf("user-1");
        (state.Active, state.EndedBecause).Should().Be((false, "The grant has ended."));
        state.EndedAt.Should().Be(world.Harness.Clock.GetUtcNow());
        world.Grants.Holds("user-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_person_who_no_longer_holds_the_product_is_refused_its_token_and_the_model_is_told()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Identity.NotEntitled.Add("user-1");
        world.Harness.Scheduler.Enqueue(Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("No access."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("does not have access");
        world.Grants.Holds("user-1").Should().BeTrue("losing one product's action ends no grant");
    }

    private static async Task<ScheduleSpec> ScheduleAsync(McpWorld world, ScheduleCheck? ifCheck = null)
    {
        var due = world.Harness.Clock.GetUtcNow().AddMinutes(10);
        var spec = new ScheduleSpec(
            "s_test", "Check the book", "Tell me what is in the book.", ScheduleKinds.Once, due, null, null, "UTC",
            ifCheck, null, "user-1", "Una", world.Harness.Clock.GetUtcNow());
        await world.Harness.Services.GetRequiredService<IConversationStore>().AddScheduleAsync(
            "sample", ConversationKeys.Of("user-1", "c1"), spec);
        return spec;
    }

    private static Task FireAsync(McpWorld world) =>
        world.Harness.Services.GetRequiredService<ScheduleBook>().FireDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

    private static async Task<IReadOnlyList<ScheduleRunInfo>> RunsAsync(McpWorld world)
    {
        using var client = world.Client();
        var list = await client.GetFromJsonAsync(HarnessRoutes.ConversationSchedules("user-1", "c1"), AgentContractsJsonContext.Default.ScheduleList);
        return list!.Schedules.Single().Runs;
    }

    [Fact]
    public async Task A_schedule_due_while_its_persons_grant_has_ended_is_suspended_once_and_fires_late_when_they_sign_in_again()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Grants.Ended("user-1", "The person revoked it.");
        world.Harness.Clock.Advance(TimeSpan.FromHours(3));

        await FireAsync(world);
        await FireAsync(world);

        var suspended = (await RunsAsync(world)).Should().ContainSingle().Subject;
        suspended.Outcome.Should().Be(ScheduleOutcomes.Suspended);
        suspended.Detail.Should().Contain("sign in again");
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().BeEmpty();

        await world.Grants.StartAsync("user-1", world.Server.PersonToken("user-1"), CancellationToken.None);
        await FireAsync(world);

        (await RunsAsync(world)).Select(r => r.Outcome).Should().Equal(ScheduleOutcomes.Suspended, ScheduleOutcomes.Missed);
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle();
    }

    // ---- the harness drives its own work ------------------------------------------------------

    [Fact]
    public async Task A_wake_whose_check_matches_is_started_by_the_harness_as_the_person_on_a_turn_nobody_started()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await ScheduleAsync(world, new ScheduleCheck(
            "list_recipes", JsonSerializer.SerializeToElement(new { query = "pan" }), "pancakes", "There are pancakes."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        world.Harness.Scheduler.Enqueue(Steps.Say("There are pancakes in the book."));
        await using var follower = await SseStream.OpenAsync(
            world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));

        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        var check = world.Tap.Bodies.Single(b => b.Contains("\"tools/call\"") && b.Contains("list_recipes"));
        JsonDocument.Parse(check).RootElement.GetProperty("params").GetProperty("_meta").GetProperty("com.thekrystalship/call")
            .GetProperty("attended").GetBoolean().Should().BeFalse("nobody started the turn the check stands for");
        var request = world.Harness.Scheduler.Requests.Last();
        request.Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content.Contains("Tell me what is in the book."));
        var runs = await RunsAsync(world);
        runs.Select(r => r.Outcome).Should().Contain(ScheduleOutcomes.Woke);
    }

    [Fact]
    public async Task A_wake_whose_check_does_not_match_starts_nothing_and_the_schedule_says_why()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, new ScheduleCheck(
            "list_recipes", JsonSerializer.SerializeToElement(new { query = "sushi" }), "pancakes", "There are pancakes."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);

        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

        world.Harness.Scheduler.Requests.Should().BeEmpty("the model was never asked");
        (await RunsAsync(world)).Last().Outcome.Should().Be(ScheduleOutcomes.Skipped);
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task Work_waits_for_a_person_whose_grant_has_ended_and_the_harness_starts_it_once_they_sign_in()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        world.Grants.Ended("user-1", "revoked");
        var driver = world.Harness.Services.GetRequiredService<WorkDriver>();

        await driver.PassAsync(CancellationToken.None);

        world.Harness.Scheduler.Requests.Should().BeEmpty();
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle("it waits");

        await world.Grants.StartAsync("user-1", world.Server.PersonToken("user-1"), CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("Here is the book."));
        await using var follower = await SseStream.OpenAsync(
            world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));
        await driver.PassAsync(CancellationToken.None);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Harness.Scheduler.Requests.Should().ContainSingle();
    }
}
