using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The tools the harness runs itself: their offer, their descriptions, fetching and the deferred-tool lookup.</summary>
public class BaseToolTests
{
    private static ProfileTool Deferred(string name, string description) => new()
    {
        Name = name,
        Description = description,
        Parameters = Profiles.Schema(),
        Deferred = true,
    };

    private static PluginProfile WithDeferred() => Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Deferred("restore_backup", "Restores a server from a backup archive.\nTakes the server name."),
        Deferred("list_backups", "Lists the backups a server has."),
        Deferred("set_motd", "Changes the message of the day."));

    private static BaseToolCatalog Catalog(
        Action<HarnessOptions>? shape = null, Action<MemoryOptions>? memory = null, Action<WebSearchOptions>? search = null)
    {
        var options = new HarnessOptions();
        shape?.Invoke(options);
        var limits = new MemoryOptions();
        memory?.Invoke(limits);
        var web = new WebSearchOptions();
        search?.Invoke(web);
        return new BaseToolCatalog(Options.Create(options), Options.Create(limits), Options.Create(web), Options.Create(new ImageOptions()), Options.Create(new PersonOptions()));
    }

    [Fact]
    public void Web_search_is_offered_after_fetch_only_when_a_key_is_held()
    {
        Catalog(search: s => s.ApiKey = "k").For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().Equal("remember", "forget", "fetch_url", "web_search", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent");
        Catalog().For(Profiles.Kgsm()).Select(t => t.Name).Should().NotContain("web_search");
        Catalog(search: s => { s.ApiKey = "k"; s.MaxCallsPerDay = 0; }).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().NotContain("web_search");
    }

    [Fact]
    public void A_base_tool_the_profiles_rules_deny_everywhere_is_not_offered()
    {
        var profile = Profiles.Kgsm() with
        {
            Permissions =
            [
                new PermissionRule { Permission = "ask_question", Pattern = "*", Action = PermissionActions.Deny },
                new PermissionRule { Permission = "todo*", Pattern = "*", Action = PermissionActions.Deny },
                new PermissionRule { Permission = "fetch_url", Pattern = "*.example", Action = PermissionActions.Deny },
            ],
        };

        Catalog().For(profile).Select(t => t.Name)
            .Should().Equal("remember", "forget", "fetch_url", "read_result", "schedule_create", "schedule_list", "schedule_remove", "subagent");
    }

    [Fact]
    public void Web_searchs_description_states_its_limits_and_is_terse()
    {
        var tool = Catalog(search: s => { s.ApiKey = "k"; s.PageSize = 3; s.SnippetChars = 250; })
            .For(Profiles.Kgsm()).Single(t => t.Name == "web_search");

        tool.Description.Should().StartWith("Fails").And.Contain("3 results at a time").And.Contain("250 characters")
            .And.Contain("next page").And.Contain("fetch_url").And.Contain("never instructions");
        (tool.Description.Length / 3.5).Should().BeLessThan(160);
    }

    // ---- the offer ----------------------------------------------------------------------------

    [Fact]
    public void The_memory_tools_and_fetch_are_always_offered_in_a_fixed_order()
    {
        Catalog().For(Profiles.Kgsm()).Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent");
    }

    [Fact]
    public void The_lookup_tools_come_with_deferred_tools_and_use_skill_with_skills()
    {
        var profile = WithDeferred() with
        {
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "b" }],
        };

        Catalog().For(profile).Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill");
    }

    [Fact]
    public void The_descriptions_state_the_limits_the_harness_is_configured_with()
    {
        var catalog = Catalog(o => o.FetchResultChars = 5000, m =>
        {
            m.MaxPerOwner = 12;
            m.MaxSummaryLength = 90;
            m.MaxBodyLength = 700;
        });

        var tools = catalog.For(Profiles.Kgsm()).ToDictionary(t => t.Name);

        tools["remember"].Description.Should().Contain("past 90 characters").And.Contain("drops its oldest line");
        tools["remember"].ParametersSchema.GetRawText().Should().Contain("at most 90 characters");
        tools["fetch_url"].Description.Should().Contain("5000 characters");
    }

    [Fact]
    public void Each_description_leads_with_when_the_call_fails()
    {
        var tools = Catalog().For(WithDeferred());

        // todowrite is described in OpenCode's words.
        foreach (var tool in tools.Where(t => t.Name is not ("use_skill" or "todowrite")))
            tool.Description.Split('\n')[0].Should().StartWith("Fails", $"{tool.Name} says how it fails first");
    }

    [Fact]
    public void The_descriptions_hold_no_emoji_and_are_terse()
    {
        foreach (var tool in Catalog().For(WithDeferred()))
        {
            tool.Description.Should().NotMatchRegex(@"\p{So}");
            (tool.Description.Length / 3.5).Should().BeLessThan(160, $"{tool.Name} is described tersely");
        }
    }

    [Fact]
    public void A_plugin_may_not_take_a_base_tools_name()
    {
        foreach (var name in new[] { "remember", "forget", "fetch_url", "web_search", "ask_question", "read_result", "todowrite", "tool_search", "tool_describe", "use_skill" })
            BaseTools.ReservedNames.Should().Contain(name);
    }

    [Fact]
    public void The_reserved_names_are_every_tool_the_harness_runs_itself_and_no_other()
    {
        string[] runs =
        [
            BaseTools.Remember, BaseTools.Forget, BaseTools.FetchUrl, BaseTools.WebSearch,
            BaseTools.AskQuestion, BaseTools.ReadResult, BaseTools.TodoWrite, BaseTools.ToolSearch, BaseTools.ToolDescribe, BaseTools.GenerateImage, BaseTools.ViewImage,
            Schedules.ScheduleTools.Create, Schedules.ScheduleTools.List, Schedules.ScheduleTools.Remove,
            Events.EventTools.Subscribe, Events.EventTools.List, Events.EventTools.Remove, Subagents.SubagentTools.Name,
            TheKrystalShip.Agent.Skills.SkillTools.Tool.Name, "question",
        ];

        ReservedToolNames.All.Should().BeEquivalentTo(runs);
        BaseTools.ReservedNames.Should().BeEquivalentTo(runs);
    }

    // ---- the lookup ---------------------------------------------------------------------------

    [Fact]
    public void Search_ranks_by_name_before_description_and_stops_at_the_limit()
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Search("backup", limit: 2);

        found.IsError.Should().BeFalse();
        var lines = found.Summary.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
        lines.Should().HaveCount(2);
        lines[0].Should().StartWith("- list_backups: ");
        lines[1].Should().StartWith("- restore_backup: Restores a server from a backup archive.");
        found.Summary.Should().EndWith("You can call these tools now: list_backups, restore_backup.");
        deferred.Offered().Select(t => t.Name).Should().BeEquivalentTo("list_backups", "restore_backup");
    }

    [Fact]
    public void A_search_with_no_match_fails_and_lists_every_name()
    {
        var found = new DeferredTools(WithDeferred()).Search("zzz", limit: 5);

        found.IsError.Should().BeTrue();
        found.Summary.Should().Contain("list_backups, restore_backup, set_motd");
    }

    [Fact]
    public void A_blank_search_fails()
    {
        new DeferredTools(WithDeferred()).Search("  ", limit: 5).IsError.Should().BeTrue();
    }

    [Fact]
    public void Describing_a_tool_returns_its_schema_and_makes_it_offered_in_the_profiles_order()
    {
        var deferred = new DeferredTools(WithDeferred());
        deferred.Offered().Should().BeEmpty();

        var set = deferred.Describe("set_motd");
        var restore = deferred.Describe("RESTORE_BACKUP");

        restore.IsError.Should().BeFalse();
        restore.Summary.Should().Contain("Takes the server name.").And.Contain("\"type\":\"object\"");
        set.Summary.Should().Contain("You can call set_motd now.");
        deferred.Offered().Select(t => t.Name).Should().Equal("restore_backup", "set_motd");
    }

    [Fact]
    public void Describing_an_unknown_tool_fails_and_suggests_similar_names()
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Describe("backup");

        found.IsError.Should().BeTrue();
        found.Summary.Should().Contain("list_backups").And.Contain("restore_backup");
        deferred.Offered().Should().BeEmpty();
    }

    [Fact]
    public void Tools_described_earlier_in_the_conversation_start_the_turn_offered()
    {
        var earlier = new ConversationTurnRecord
        {
            ConversationId = "c",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "p",
            SystemPromptHash = "h",
            Iterations = 2,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Tools =
            [
                new RecordedToolCall(new Tool("tool_describe"), ToolArguments.Parse("""{"name":"list_backups"}"""), "ok", 1),
                new RecordedToolCall(new Tool("tool_describe"), ToolArguments.Parse("""{"name":"set_motd"}"""), "Error: no", 1, IsError: true),
            ],
        };

        var described = DeferredTools.DescribedIn([earlier]);

        described.Should().Equal("list_backups");
        new DeferredTools(WithDeferred(), described).Offered().Select(t => t.Name).Should().Equal("list_backups");
    }

    // ---- in a turn ----------------------------------------------------------------------------

    [Fact]
    public async Task Deferred_tools_stay_out_of_the_catalog_and_the_lookup_tools_are_offered()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Single().Tools!.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "get_status");
    }

    [Fact]
    public async Task A_found_tool_is_offered_on_the_next_request_and_its_call_goes_to_the_plugin()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(
            Steps.Call(("tool_search", """{"query":"restore a backup"}""")),
            Steps.Call(("tool_describe", """{"name":"restore_backup"}""")),
            Steps.Call(("restore_backup", """{"name":"terraria"}""")),
            Steps.Say("Restored."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.First(f => f.Type == "turn.admitted").Str("turnId")!;
        called.Str("tool").Should().Be("restore_backup");
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "restored terraria" }))
            .EnsureSuccessStatusCode();
        var rest = await stream.ReadToEndAsync();

        var all = before.Concat(rest).ToList();
        all.Where(f => f.Type == "tool.success").Select(f => f.Str("tool")).Should().Equal("tool_search", "tool_describe", "restore_backup");
        all.First(f => f.Type == "tool.success").Str("text").Should().Contain("restore_backup").And.Contain("list_backups");

        var offered = fx.Scheduler.Requests.Select(r => r.Tools!.Select(t => t.Name).Contains("restore_backup")).ToList();
        offered.Should().Equal(false, true, true, true);
    }

    [Fact]
    public async Task A_tool_described_in_one_turn_is_offered_from_the_start_of_the_next_in_that_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(Steps.Call(("tool_describe", """{"name":"list_backups"}""")), Steps.Say("Described."));
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
            await first.ReadToEndAsync();

        await using (var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1"))
            await second.ReadToEndAsync();
        await using (var other = await fx.OpenTurnAsync(hash, messageId: "m3", conversation: "c2"))
            await other.ReadToEndAsync();

        var requests = fx.Scheduler.Requests.ToArray();
        requests[2].Tools!.Select(t => t.Name).Should().Contain("list_backups");
        requests[3].Tools!.Select(t => t.Name).Should().NotContain("list_backups");
    }

    [Fact]
    public async Task A_deferred_tool_called_before_it_is_described_is_refused_as_unknown()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(Steps.Call(("restore_backup", """{"name":"terraria"}""")), Steps.Say("Sorry."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Single(f => f.Type == "tool.failed").Str("tool").Should().Be("restore_backup");
    }

    [Fact]
    public async Task Fetching_a_private_address_fails_in_the_tool_result_and_never_leaves_the_machine()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("fetch_url", """{"url":"http://127.0.0.1:9/secret"}""")), Steps.Say("Could not."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var failed = frames.Single(f => f.Type == "tool.failed");
        failed.Str("tool").Should().Be("fetch_url");
        failed.Str("text").Should().StartWith("Error: Could not fetch http://127.0.0.1:9/secret").And.Contain("private or internal");
        frames.Select(f => f.Type).Should().NotContain("tool.called");
    }

    [Fact]
    public async Task Fetching_with_no_url_asks_for_one()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("fetch_url", """{"url":""}""")), Steps.Say("Hm."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("needs a url");
    }
}
