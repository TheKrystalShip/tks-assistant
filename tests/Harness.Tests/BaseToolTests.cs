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
        Deferred("set_motd", "Changes the message of the day.")) with
    {
        Skills =
        [
            new ProfileSkill { Name = "restore-backup", Description = "Restore.", Body = "b", AllowedTools = ["restore_backup", "list_backups", "set_motd"] },
            new ProfileSkill { Name = "troubleshoot", Description = "Trouble.", Body = "b", AllowedTools = ["list_backups"] },
        ],
    };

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
            .Should().Equal("remember", "forget", "fetch_url", "web_search", "ask_question", "read", "grep", "glob", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill");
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
            .Should().Equal("remember", "forget", "fetch_url", "read", "grep", "glob", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill");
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
            "remember", "forget", "fetch_url", "ask_question", "read", "grep", "glob", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill");
    }

    [Fact]
    public void The_lookup_tools_come_with_deferred_tools_and_use_skill_with_skills()
    {
        var profile = WithDeferred() with
        {
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "b" }],
        };

        Catalog().For(profile).Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read", "grep", "glob", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill");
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

        // todowrite is described in OpenCode's words, and the file tools as the open harnesses describe theirs.
        foreach (var tool in tools.Where(t => t.Name is not ("use_skill" or "todowrite" or "read" or "grep" or "glob")))
            tool.Description.Split('\n')[0].Should().StartWith("Fails", $"{tool.Name} says how it fails first");
    }

    [Fact]
    public void The_file_tools_say_first_what_they_do_and_name_the_conversations_mounts_and_the_agents()
    {
        var profile = WithDeferred() with { Mount = new AgentMount { Path = "/servers", Writable = true } };

        var tools = Catalog().For(profile).ToDictionary(t => t.Name);

        Catalog().For(profile).Select(t => t.Name).Should().ContainInOrder("ask_question", "read", "write", "edit", "grep", "glob", "todowrite");
        tools["read"].Description.Should().StartWith("Read a file, or list a folder. The files are under /conversation/attachments, /conversation/results, /skills and /servers;");
        tools["write"].Description.Should().StartWith("Write a whole file").And.Contain("Files under /servers can be changed");
        tools["edit"].Description.Should().StartWith("Replace exact text in a file.");
        tools["grep"].Description.Should().StartWith("grep -rnE over the files");
        tools["glob"].Description.Should().StartWith("Find files by a glob pattern");
        Catalog().For(WithDeferred()).Select(t => t.Name).Should().NotContain(["write", "edit"], "no mount is writable");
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
        foreach (var name in new[] { "remember", "forget", "fetch_url", "web_search", "ask_question", "read", "grep", "glob", "todowrite", "tool_search", "tool_describe", "use_skill" })
            BaseTools.ReservedNames.Should().Contain(name);
    }

    [Fact]
    public void The_reserved_names_are_every_tool_the_harness_runs_itself_and_no_other()
    {
        string[] runs =
        [
            BaseTools.Remember, BaseTools.Forget, BaseTools.FetchUrl, BaseTools.WebSearch,
            BaseTools.AskQuestion, BaseTools.Read, BaseTools.Write, BaseTools.Edit, BaseTools.Grep, BaseTools.Glob, BaseTools.TodoWrite, BaseTools.ToolSearch, BaseTools.ToolDescribe, BaseTools.ToolCall, BaseTools.GenerateImage, BaseTools.ViewImage,
            Schedules.ScheduleTools.Create, Schedules.ScheduleTools.List, Schedules.ScheduleTools.Remove,
            Events.EventTools.Subscribe, Events.EventTools.List, Events.EventTools.Remove, Subagents.SubagentTools.Name,
            TheKrystalShip.Agent.Skills.SkillTools.Tool.Name, "question",
        ];

        ReservedToolNames.All.Should().BeEquivalentTo(runs);
        BaseTools.ReservedNames.Should().BeEquivalentTo(runs);
    }

    [Fact]
    public void The_reserved_skill_names_are_the_harnesss_own_skills()
    {
        ReservedSkillNames.All.Should().Equal(HarnessSkills.Cron);
    }

    // ---- the cron skill -----------------------------------------------------------------------

    private static PluginProfile WithEvents() => Profiles.Kgsm() with
    {
        Events = [new ProfileEvent { Name = "server.stopped", Title = "A server stops", Description = "A server stops." }],
    };

    [Fact]
    public void Cron_lists_the_schedule_tools_and_the_event_tools_only_for_an_agent_that_offers_events()
    {
        var cron = HarnessSkills.CronFor(Profiles.Kgsm())!;
        cron.AllowedTools.Should().Equal("schedule_create", "schedule_list", "schedule_remove");
        cron.Description.Should().NotContain("event");
        cron.Body.Split('\n').Should().HaveCount(3).And.OnlyContain(line => line.StartsWith("- schedule_"));

        var watching = HarnessSkills.CronFor(WithEvents())!;
        watching.AllowedTools.Should().Equal(
            "schedule_create", "schedule_list", "schedule_remove", "event_subscribe", "event_list", "event_remove");
        watching.Description.Should().Contain("subscribing to events");
        HarnessSkills.SkillsOf(WithEvents()).Select(s => s.Name).Should().Equal(HarnessSkills.Cron);
    }

    [Fact]
    public void The_schedule_and_event_tools_are_deferred_tools_the_cron_skill_lists()
    {
        HarnessSkills.DeferredOf(WithDeferred() with { Events = WithEvents().Events }).Select(t => t.Name).Should().Equal(
            "restore_backup", "list_backups", "set_motd",
            "schedule_create", "schedule_list", "schedule_remove", "event_subscribe", "event_list", "event_remove");
        HarnessSkills.DeferredOf(Profiles.Kgsm()).Should().OnlyContain(t => t.Deferred);
    }

    [Fact]
    public void A_tool_the_rules_deny_everywhere_leaves_cron_and_a_profile_denying_them_all_has_no_cron()
    {
        var some = Profiles.Kgsm() with
        {
            Permissions = [new PermissionRule { Permission = "schedule_remove", Pattern = "*", Action = PermissionActions.Deny }],
        };
        HarnessSkills.CronFor(some)!.AllowedTools.Should().Equal("schedule_create", "schedule_list");
        HarnessSkills.CronFor(some)!.Body.Should().NotContain("schedule_remove");

        var none = Profiles.Kgsm() with
        {
            Permissions = [new PermissionRule { Permission = "schedule_*", Pattern = "*", Action = PermissionActions.Deny }],
        };
        HarnessSkills.CronFor(none).Should().BeNull();
        HarnessSkills.SkillsOf(none).Should().BeEmpty();
        HarnessSkills.DeferredOf(none).Should().BeEmpty();
        Catalog().For(none).Select(t => t.Name).Should().NotContain(["use_skill", "tool_search", "schedule_create"]);
    }

    [Fact]
    public void A_first_schedule_call_before_cron_is_refused_naming_it_and_loading_cron_brings_its_tools_in()
    {
        var refused = new DeferredTools(Profiles.Kgsm());
        refused.Refusal("schedule_create").Should().Contain("schedule_create is part of a skill's steps")
            .And.Contain("the cron skill is for").And.EndWith("call schedule_create again.");
        refused.Refusal("schedule_create").Should().BeNull("the refusal brought it in");

        var loaded = new DeferredTools(Profiles.Kgsm());
        loaded.OfferForSkill(HarnessSkills.CronFor(Profiles.Kgsm())!.AllowedTools!)
            .Should().Be("You can call these tools now: schedule_create, schedule_list, schedule_remove.");
        loaded.Refusal("schedule_list").Should().BeNull();
    }

    [Fact]
    public void Bridged_loading_cron_lists_its_tools_whole_and_cron_given_as_a_tool_is_answered_with_them()
    {
        var bridged = new DeferredTools(Profiles.Kgsm(), bridged: true);

        bridged.BridgeAnswer("cron").Should().Contain("cron is a skill, not a tool").And.Contain("<tool name=\"schedule_create\">");
        bridged.OfferForSkill(HarnessSkills.CronFor(Profiles.Kgsm())!.AllowedTools!)
            .Should().Contain("<tool name=\"schedule_list\">").And.Contain("tool_call");
        bridged.Refusal("schedule_remove").Should().BeNull();
    }

    // ---- the lookup ---------------------------------------------------------------------------

    [Fact]
    public void Search_ranks_by_name_before_description_stops_at_the_limit_and_makes_what_it_found_callable()
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Search("backup", limit: 2);

        found.IsError.Should().BeFalse();
        var lines = found.Summary.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
        lines.Should().HaveCount(2);
        lines[0].Should().StartWith("- list_backups: ");
        lines[1].Should().StartWith("- restore_backup: Restores a server from a backup archive.");
        found.Summary.Should().EndWith("You can call these tools now: list_backups, restore_backup.");
        deferred.Refusal("list_backups").Should().BeNull();
        deferred.Refusal("restore_backup").Should().BeNull();
        deferred.Refusal("set_motd").Should().NotBeNull();
    }

    [Fact]
    public void A_search_with_no_match_fails_and_lists_every_name()
    {
        var found = new DeferredTools(WithDeferred()).Search("zzz", limit: 5);

        found.IsError.Should().BeTrue();
        found.Summary.Should().Contain("list_backups, restore_backup, schedule_create, schedule_list, schedule_remove, set_motd");
    }

    [Fact]
    public void A_blank_search_fails()
    {
        new DeferredTools(WithDeferred()).Search("  ", limit: 5).IsError.Should().BeTrue();
    }

    [Fact]
    public void Describing_a_tool_returns_its_schema_and_makes_it_callable()
    {
        var deferred = new DeferredTools(WithDeferred());

        var set = deferred.Describe("set_motd");
        var restore = deferred.Describe("RESTORE_BACKUP");

        restore.IsError.Should().BeFalse();
        restore.Summary.Should().Contain("Takes the server name.").And.Contain("\"type\":\"object\"");
        set.Summary.Should().Contain("You can call set_motd now.");
        deferred.Refusal("set_motd").Should().BeNull();
        deferred.Refusal("restore_backup").Should().BeNull();
        deferred.Refusal("list_backups").Should().NotBeNull();
    }

    [Fact]
    public void Describing_an_unknown_tool_fails_and_suggests_similar_names()
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Describe("backup");

        found.IsError.Should().BeTrue();
        found.Summary.Should().Contain("list_backups").And.Contain("restore_backup");
        deferred.Refusal("list_backups").Should().NotBeNull();
    }

    [Fact]
    public void A_first_call_is_refused_once_naming_the_skills_that_list_it_and_a_tool_no_skill_lists_runs()
    {
        var profile = WithDeferred() with { Tools = [.. WithDeferred().Tools, Deferred("wipe_logs", "Wipes the logs.")] };
        var deferred = new DeferredTools(profile);

        deferred.Refusal("restore_backup").Should().Be(
            "Nothing was done: restore_backup is part of a skill's steps. When the request is what the restore-backup skill is for, "
            + "load it with use_skill and follow its steps; otherwise call restore_backup again.");
        deferred.Refusal("restore_backup").Should().BeNull("the refusal brought it in");
        deferred.Refusal("list_backups").Should().Be(
            "Nothing was done: list_backups is part of a skill's steps. When the request is what one of the skills restore-backup, troubleshoot is for, "
            + "load it with use_skill and follow its steps; otherwise call list_backups again.");
        deferred.Refusal("wipe_logs").Should().BeNull("no skill lists it");
        deferred.Refusal("get_status").Should().BeNull();

        var loaded = new DeferredTools(profile);
        loaded.OfferForSkill(["restore_backup", "list_backups", "get_status"]).Should().Be("You can call these tools now: restore_backup, list_backups.");
        loaded.Refusal("restore_backup").Should().BeNull();
    }

    [Fact]
    public void Tools_described_earlier_in_the_conversation_start_the_turn_callable()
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
        var deferred = new DeferredTools(WithDeferred(), described);
        deferred.Refusal("list_backups").Should().BeNull();
        deferred.Refusal("set_motd").Should().NotBeNull();
    }

    // ---- in a turn ----------------------------------------------------------------------------

    [Fact]
    public async Task Every_tool_is_declared_from_the_first_request_in_the_profiles_order_with_the_lookup_tools()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Single().Tools!.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read", "grep", "glob", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill",
            "get_status", "restore_backup", "list_backups", "set_motd");
    }

    [Fact]
    public async Task A_found_tool_is_called_on_the_plugin_and_no_request_of_the_turn_changes_the_tools()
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

        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(4);
        requests.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().Equal(requests[0].Tools!.Select(t => t.Name)));
    }

    [Fact]
    public async Task A_tool_described_in_one_turn_is_callable_in_the_next_of_that_conversation_and_not_in_another()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(Steps.Call(("tool_describe", """{"name":"set_motd"}""")), Steps.Say("Described."));
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
            await first.ReadToEndAsync();

        fx.Scheduler.Enqueue(Steps.Call(("set_motd", """{"name":"terraria"}""")), Steps.Say("Set."));
        await using (var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1"))
        {
            var (called, before) = await second.UntilAsync("tool.called");
            var turnId = before.First(f => f.Type == "turn.admitted").Str("turnId")!;
            called.Str("tool").Should().Be("set_motd");
            (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "set" })).EnsureSuccessStatusCode();
            await second.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(Steps.Call(("set_motd", """{"name":"terraria"}""")), Steps.Say("Could not."));
        await using var other = await fx.OpenTurnAsync(hash, messageId: "m3", conversation: "c2");
        var frames = await other.ReadToEndAsync();
        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("set_motd is part of a skill's steps");
    }

    [Fact]
    public async Task A_first_call_before_the_tool_is_brought_in_is_refused_with_its_skill_and_the_next_runs_on_the_agent()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(
            Steps.Call(("restore_backup", """{"name":"terraria"}""")),
            Steps.Call(("restore_backup", """{"name":"terraria"}""")),
            Steps.Say("Restored."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1");
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.First(f => f.Type == "turn.admitted").Str("turnId")!;
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "restored" })).EnsureSuccessStatusCode();
        var all = before.Concat(await stream.ReadToEndAsync()).ToList();

        var failed = all.Single(f => f.Type == "tool.failed");
        failed.Str("tool").Should().Be("restore_backup");
        failed.Str("text").Should().Contain("When the request is what the restore-backup skill is for, load it with use_skill");
        called.Str("tool").Should().Be("restore_backup");

        // The refusal brought the tool in for the rest of the conversation.
        fx.Scheduler.Enqueue(Steps.Call(("restore_backup", """{"name":"terraria"}""")), Steps.Say("Again."));
        await using var next = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1");
        (await next.UntilAsync("tool.called")).Found.Str("tool").Should().Be("restore_backup");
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
