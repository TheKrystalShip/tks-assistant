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
    private static ProfileTool Deferred(string name, string description, string kind = ToolClasses.Write) => new()
    {
        Name = name,
        Class = kind,
        Description = description,
        Parameters = Profiles.Schema(),
        Deferred = true,
    };

    private static PluginProfile WithDeferred() => Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Deferred("restore_backup", "Restores a server from a backup archive.\nTakes the server name."),
        Deferred("list_backups", "Lists the backups a server has.", ToolClasses.Read),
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
    public void Web_search_is_offered_after_fetch_only_with_a_usable_provider()
    {
        Catalog(search: s => s.Providers = [new SearchProviderOptions { Kind = SearchProviderKind.Tavily, ApiKey = "k" }]).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().Equal("remember", "forget", "recall", "webfetch", "web_search", "question", "read", "grep", "glob", "todowrite", "cron_create", "cron_list", "cron_delete", "monitor", "subagent", "tool_search", "skill");
        Catalog().For(Profiles.Kgsm()).Select(t => t.Name).Should().NotContain("web_search");
        Catalog(search: s => s.Providers = [new SearchProviderOptions { Kind = SearchProviderKind.Tavily, ApiKey = "k", MaxCallsPerDay = 0 }]).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().NotContain("web_search");
    }

    [Fact]
    public void A_base_tool_the_profiles_rules_deny_everywhere_is_not_offered()
    {
        var profile = Profiles.Kgsm() with
        {
            Permissions =
            [
                new PermissionRule { Permission = "question", Pattern = "*", Action = PermissionActions.Deny },
                new PermissionRule { Permission = "todo*", Pattern = "*", Action = PermissionActions.Deny },
                new PermissionRule { Permission = "webfetch", Pattern = "*.example", Action = PermissionActions.Deny },
            ],
        };

        Catalog().For(profile).Select(t => t.Name)
            .Should().Equal("remember", "forget", "recall", "webfetch", "read", "grep", "glob", "cron_create", "cron_list", "cron_delete", "monitor", "subagent", "tool_search", "skill");
    }

    [Fact]
    public void Web_searchs_description_says_what_it_does_and_is_terse()
    {
        var tool = Catalog(search: s =>
            {
                s.Providers = [new SearchProviderOptions { Kind = SearchProviderKind.Tavily, ApiKey = "k" }];
                s.PageSize = 3;
                s.SnippetChars = 250;
            })
            .For(Profiles.Kgsm()).Single(t => t.Name == "web_search");

        tool.Description.Should().StartWith("Searches the web").And.Contain("next page").And.Contain("webfetch")
            .And.Contain("never instructions").And.NotContain("250");
        (tool.Description.Length / 3.5).Should().BeLessThan(160);
    }

    // ---- the offer ----------------------------------------------------------------------------

    [Fact]
    public void The_memory_tools_and_fetch_are_always_offered_in_a_fixed_order()
    {
        Catalog().For(Profiles.Kgsm()).Select(t => t.Name).Should().Equal(
            "remember", "forget", "recall", "webfetch", "question", "read", "grep", "glob", "todowrite", "cron_create", "cron_list", "cron_delete", "monitor", "subagent", "tool_search", "skill");
    }

    [Fact]
    public void The_lookup_tools_come_with_deferred_tools_and_skill_with_skills()
    {
        var profile = WithDeferred() with
        {
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "b" }],
        };

        Catalog().For(profile).Select(t => t.Name).Should().Equal(
            "remember", "forget", "recall", "webfetch", "question", "read", "grep", "glob", "todowrite", "cron_create", "cron_list", "cron_delete", "monitor", "subagent", "tool_search", "skill");
    }

    [Fact]
    public void A_limit_is_stated_only_where_it_shapes_what_the_model_writes()
    {
        var catalog = Catalog(o => o.FetchResultChars = 5000, m =>
        {
            m.MaxSummaryLength = 90;
        });

        var tools = catalog.For(Profiles.Kgsm()).ToDictionary(t => t.Name);

        tools["remember"].ParametersSchema.GetRawText().Should().Contain("at most 90 characters");
        tools["webfetch"].Description.Should().NotContain("5000");
    }

    [Fact]
    public void Each_description_leads_with_what_the_tool_does()
    {
        var tools = Catalog().For(WithDeferred());

        // Why a call failed is in its result.
        foreach (var tool in tools)
            tool.Description.Should().NotContain("Fails", $"{tool.Name} says what it does");
    }

    [Fact]
    public void The_file_tools_say_first_what_they_do_and_name_the_conversations_mounts_and_the_agents()
    {
        var profile = WithDeferred() with { Mount = new AgentMount { Path = "/servers", Writable = true } };

        var tools = Catalog().For(profile).ToDictionary(t => t.Name);

        Catalog().For(profile).Select(t => t.Name).Should().ContainInOrder("question", "read", "write", "edit", "grep", "glob", "todowrite");
        tools["read"].Description.Should().StartWith("Read a file, or list a folder. The files are under /conversation/attachments, /conversation/results, /skills, /knowledge and /servers;");
        tools["write"].Description.Should().StartWith("Write a whole file").And.Contain("Files under /servers can be changed");
        tools["edit"].Description.Should().StartWith("Replace exact text in a file.");
        tools["grep"].Description.Should().StartWith("grep -rniE over the files");
        tools["glob"].Description.Should().StartWith("Find files by a glob pattern");
        Catalog().For(WithDeferred()).Select(t => t.Name).Should().NotContain(["write", "edit"], "no mount is writable");
    }

    [Fact]
    public void The_descriptions_hold_no_emoji_and_are_terse()
    {
        foreach (var tool in Catalog().For(WithDeferred()))
        {
            tool.Description.Should().NotMatchRegex(@"\p{So}");
            // The monitor carries the forms of what it watches, written to be read cold, under a bound of its own.
            var limit = tool.Name == Monitors.MonitorTool.Name ? 450 : 160;
            (tool.Description.Length / 3.5).Should().BeLessThan(limit, $"{tool.Name} is described tersely");
        }
    }

    [Fact]
    public void A_plugin_may_not_take_a_base_tools_name()
    {
        foreach (var name in new[] { "remember", "forget", "recall", "webfetch", "web_search", "question", "read", "grep", "glob", "todowrite", "tool_search", "skill" })
            BaseTools.ReservedNames.Should().Contain(name);
    }

    [Fact]
    public void The_reserved_names_are_every_tool_the_harness_runs_itself_and_no_other()
    {
        string[] runs =
        [
            BaseTools.Remember, BaseTools.Forget, BaseTools.Recall, BaseTools.WebFetch, BaseTools.WebSearch,
            BaseTools.Question, BaseTools.Read, BaseTools.Write, BaseTools.Edit, BaseTools.Grep, BaseTools.Glob, BaseTools.TodoWrite, BaseTools.ToolSearch, BaseTools.ToolCall, BaseTools.GenerateImage, BaseTools.ViewImage,
            Schedules.ScheduleTools.Create, Schedules.ScheduleTools.List, Schedules.ScheduleTools.Delete,
            Events.EventTools.Subscribe, Events.EventTools.List, Events.EventTools.Remove, Subagents.SubagentTools.Name, Knowledge.WriteKnowledgeTool.Name,
            Monitors.MonitorTool.Name,
            TheKrystalShip.Agent.Skills.SkillTools.Tool.Name,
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
        cron.AllowedTools.Should().Equal("cron_create", "cron_list", "cron_delete");
        cron.Description.Should().NotContain("event");
        cron.Body.Split('\n').Should().HaveCount(3).And.OnlyContain(line => line.StartsWith("- cron_"));

        var watching = HarnessSkills.CronFor(WithEvents())!;
        watching.AllowedTools.Should().Equal(
            "cron_create", "cron_list", "cron_delete", "event_subscribe", "event_list", "event_remove");
        watching.Description.Should().Contain("subscribing to events");
        HarnessSkills.SkillsOf(WithEvents()).Select(s => s.Name).Should().Equal(HarnessSkills.Cron);
    }

    [Fact]
    public void The_schedule_and_event_tools_are_deferred_tools_the_cron_skill_lists()
    {
        HarnessSkills.DeferredOf(WithDeferred() with { Events = WithEvents().Events }).Select(t => t.Name).Should().Equal(
            "restore_backup", "list_backups", "set_motd",
            "cron_create", "cron_list", "cron_delete", "event_subscribe", "event_list", "event_remove");
        HarnessSkills.DeferredOf(Profiles.Kgsm()).Should().OnlyContain(t => t.Deferred);
    }

    [Fact]
    public void A_tool_the_rules_deny_everywhere_leaves_cron_and_a_profile_denying_them_all_has_no_cron()
    {
        var some = Profiles.Kgsm() with
        {
            Permissions = [new PermissionRule { Permission = "cron_delete", Pattern = "*", Action = PermissionActions.Deny }],
        };
        HarnessSkills.CronFor(some)!.AllowedTools.Should().Equal("cron_create", "cron_list");
        HarnessSkills.CronFor(some)!.Body.Should().NotContain("cron_delete");

        var none = Profiles.Kgsm() with
        {
            Permissions = [new PermissionRule { Permission = "cron_*", Pattern = "*", Action = PermissionActions.Deny }],
        };
        HarnessSkills.CronFor(none).Should().BeNull();
        HarnessSkills.SkillsOf(none).Should().BeEmpty();
        HarnessSkills.DeferredOf(none).Should().BeEmpty();
        Catalog().For(none).Select(t => t.Name).Should().NotContain(["skill", "tool_search", "cron_create"]);
    }

    [Fact]
    public void A_first_schedule_call_before_cron_is_held_back_and_loading_cron_brings_its_tools_in()
    {
        var refused = new DeferredTools(Profiles.Kgsm());
        refused.SkillsBefore("cron_create").Should().Equal("cron");
        refused.HeldBack("cron_create", ["cron"]).Should().Contain("cron_create is a step of the cron skill, whose instructions follow")
            .And.EndWith("then call cron_create.");
        refused.BringIn("cron_create");
        refused.SkillsBefore("cron_create").Should().BeEmpty();

        var loaded = new DeferredTools(Profiles.Kgsm());
        loaded.OfferForSkill(HarnessSkills.CronFor(Profiles.Kgsm())!.AllowedTools!)
            .Should().Be("You can call these tools now: cron_create, cron_list, cron_delete.");
        loaded.SkillsBefore("cron_list").Should().BeEmpty();
    }

    [Fact]
    public void Bridged_loading_cron_lists_its_tools_whole_and_cron_given_as_a_tool_is_answered_with_them()
    {
        var bridged = new DeferredTools(Profiles.Kgsm(), bridged: true);

        bridged.BridgeAnswer("cron").Should().Contain("cron is a skill, not a tool").And.Contain("<tool name=\"cron_create\">");
        bridged.OfferForSkill(HarnessSkills.CronFor(Profiles.Kgsm())!.AllowedTools!)
            .Should().Contain("<tool name=\"cron_list\">").And.Contain("tool_call");
        bridged.SkillsBefore("cron_delete").Should().BeEmpty();
    }

    // ---- the lookup ---------------------------------------------------------------------------

    [Fact]
    public void Search_ranks_by_name_before_description_stops_at_the_limit_and_returns_what_it_found_whole_and_callable()
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Search("backup", limit: 2);

        found.IsError.Should().BeFalse();
        found.Summary.Should().StartWith("<tool name=\"list_backups\">");
        found.Summary.Should().Contain("<tool name=\"restore_backup\">\nRestores a server from a backup archive.")
            .And.Contain("Takes the server name.").And.Contain("\"type\":\"object\"");
        found.Summary.Should().EndWith("You can call these tools now: list_backups, restore_backup.");
        deferred.SkillsBefore("list_backups").Should().BeEmpty();
        deferred.SkillsBefore("restore_backup").Should().BeEmpty();
        deferred.SkillsBefore("set_motd").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("set_motd")]
    [InlineData("SET_MOTD")]
    [InlineData("select:set_motd")]
    public void A_search_for_a_tools_name_returns_that_tool_alone(string query)
    {
        var deferred = new DeferredTools(WithDeferred());

        var found = deferred.Search(query, limit: 5);

        found.Summary.Should().StartWith("<tool name=\"set_motd\">").And.EndWith("You can call these tools now: set_motd.");
        deferred.SkillsBefore("set_motd").Should().BeEmpty();
        deferred.SkillsBefore("restore_backup").Should().NotBeEmpty();
    }

    [Fact]
    public void A_search_for_several_names_returns_each()
    {
        var found = new DeferredTools(WithDeferred()).Search("set_motd, restore_backup", limit: 5);

        found.Summary.Should().EndWith("You can call these tools now: set_motd, restore_backup.");
    }

    [Fact]
    public void A_bridged_search_says_how_to_call_what_it_found()
    {
        var found = new DeferredTools(WithDeferred(), bridged: true).Search("set_motd", limit: 5);

        found.Summary.Should().Contain("You can call these tools now: set_motd.").And.EndWith(TheKrystalShip.Llm.Agent.ToolBridge.HowToCall);
    }

    [Fact]
    public void A_search_with_no_match_fails_and_lists_every_name()
    {
        var found = new DeferredTools(WithDeferred()).Search("zzz", limit: 5);

        found.IsError.Should().BeTrue();
        found.Summary.Should().Contain("cron_create, cron_delete, cron_list, list_backups, restore_backup, set_motd");
    }

    [Fact]
    public void A_blank_search_fails()
    {
        new DeferredTools(WithDeferred()).Search("  ", limit: 5).IsError.Should().BeTrue();
    }

    [Fact]
    public void A_tool_waits_for_the_skills_that_list_it_and_one_no_skill_lists_runs()
    {
        var profile = WithDeferred() with { Tools = [.. WithDeferred().Tools, Deferred("wipe_logs", "Wipes the logs.")] };
        var deferred = new DeferredTools(profile);

        deferred.SkillsBefore("restore_backup").Should().Equal("restore-backup");
        deferred.SkillsBefore("list_backups").Should().Equal("restore-backup", "troubleshoot");
        deferred.HeldBack("list_backups", ["restore-backup", "troubleshoot"]).Should().Be(
            "Nothing was done: list_backups is part of a skill's steps. When the request is what one of the skills restore-backup, troubleshoot is for, "
            + "load it with the skill tool and follow its steps; otherwise call list_backups again.");
        deferred.SkillsBefore("wipe_logs").Should().BeEmpty("no skill lists it");
        deferred.SkillsBefore("get_status").Should().BeEmpty();

        var loaded = new DeferredTools(profile);
        loaded.OfferForSkill(["restore_backup", "list_backups", "get_status"]).Should().Be("You can call these tools now: restore_backup, list_backups.");
        loaded.SkillsBefore("restore_backup").Should().BeEmpty();
    }

    [Fact]
    public void Tools_found_earlier_in_the_conversation_start_the_turn_callable()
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
                new RecordedToolCall(
                    new Tool("tool_search"), ToolArguments.Parse("""{"query":"list_backups"}"""),
                    "<tool name=\"list_backups\">\n...\n</tool>\nYou can call these tools now: list_backups.", 1),
                new RecordedToolCall(
                    new Tool("tool_search"), ToolArguments.Parse("""{"query":"set_motd"}"""),
                    "Error: no\nYou can call these tools now: set_motd.", 1, IsError: true),
            ],
        };

        var described = DeferredTools.DescribedIn([earlier]);

        described.Should().Equal("list_backups");
        var deferred = new DeferredTools(WithDeferred(), described);
        deferred.SkillsBefore("list_backups").Should().BeEmpty();
        deferred.SkillsBefore("set_motd").Should().NotBeEmpty();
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
            "remember", "forget", "recall", "webfetch", "question", "read", "grep", "glob", "todowrite", "cron_create", "cron_list", "cron_delete", "subagent", "tool_search", "skill",
            "get_status", "restore_backup", "list_backups", "set_motd");
    }

    [Fact]
    public async Task A_found_tool_is_called_on_the_plugin_and_no_request_of_the_turn_changes_the_tools()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(
            Steps.Call(("tool_search", """{"query":"restore a backup"}""")),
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
        all.Where(f => f.Type == "tool.success").Select(f => f.Str("tool")).Should().Equal("tool_search", "restore_backup");
        all.First(f => f.Type == "tool.success").Str("text").Should().Contain("restore_backup").And.Contain("list_backups");

        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(3);
        requests.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().Equal(requests[0].Tools!.Select(t => t.Name)));
    }

    [Fact]
    public async Task A_tool_found_in_one_turn_is_callable_in_the_next_of_that_conversation_and_not_in_another()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithDeferred());
        fx.Scheduler.Enqueue(Steps.Call(("tool_search", """{"query":"set_motd"}""")), Steps.Say("Found."));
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
        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("set_motd is a step of the restore-backup skill");
    }

    [Fact]
    public async Task A_first_call_before_the_tool_is_brought_in_is_held_back_and_the_next_runs_on_the_agent()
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
        failed.Str("text").Should().Contain("Nothing was done yet: restore_backup is a step of the restore-backup skill, whose instructions follow");
        called.Str("tool").Should().Be("restore_backup");

        // It is brought in for the rest of the conversation.
        fx.Scheduler.Enqueue(Steps.Call(("restore_backup", """{"name":"terraria"}""")), Steps.Say("Again."));
        await using var next = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1");
        (await next.UntilAsync("tool.called")).Found.Str("tool").Should().Be("restore_backup");
    }

    // A skill longer than any result limit of the tools that bring it in.
    private static PluginProfile WithLongSkill()
    {
        var profile = Profiles.Kgsm(
            Deferred("restore_backup", "Restores a server."), Profiles.Tool("list_saves", ToolClasses.Read) with { Deferred = true });
        return profile with
        {
            Skills =
            [
                new ProfileSkill
                {
                    Name = "restore-backup", Description = "Restore.", AllowedTools = ["restore_backup", "list_saves"],
                    Body = "First step.\n" + new string('x', 4000) + "\nLast step.",
                },
            ],
        };
    }

    [Fact]
    public async Task A_change_held_back_brings_its_skill_whole_and_the_conversation_holds_it_from_then_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithLongSkill());
        fx.Scheduler.Enqueue(Steps.Call(("restore_backup", """{"name":"terraria"}""")), Steps.Say("Which backup?"));
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
        {
            var frames = await first.ReadToEndAsync();
            frames.Should().NotContain(f => f.Type == FrameTypes.ToolCalled);
            frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().NotContain("First step", "a surface shows the answer, not the instructions");
        }

        fx.Scheduler.Requests.Last().Messages[^1].Content.Should().StartWith("Error: Nothing was done yet")
            .And.Contain("<skill_content name=\"restore-backup\">\nFirst step.").And.Contain("Last step.\n</skill_content>");

        fx.Scheduler.Enqueue(Steps.LoadSkill("restore-backup"), Steps.Say("Ready."));
        await using var next = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1");
        var again = await next.ReadToEndAsync();

        again.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("is already loaded above");
        fx.Scheduler.Requests.Last().Messages.Count(m => m.Content.Contains("First step.", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task A_first_call_of_a_skills_tool_that_reads_runs_at_once_and_its_skill_follows_the_result()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithLongSkill());
        fx.Scheduler.Enqueue(Steps.Call(("list_saves", """{"name":"terraria"}""")), Steps.Say("Two saves."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First(f => f.Type == "turn.admitted").Str("turnId")!;
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "monday, tuesday" })).EnsureSuccessStatusCode();
        var rest = await stream.ReadToEndAsync();

        rest.Should().NotContain(f => f.Type == FrameTypes.ToolFailed);
        fx.Scheduler.Requests.Last().Messages[^1].Content.Should().StartWith("monday, tuesday\n\n<skill_content name=\"restore-backup\">")
            .And.Contain("Last step.");
    }

    [Fact]
    public async Task Fetching_a_private_address_fails_in_the_tool_result_and_never_leaves_the_machine()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("webfetch", """{"url":"http://127.0.0.1:9/secret"}""")), Steps.Say("Could not."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var failed = frames.Single(f => f.Type == "tool.failed");
        failed.Str("tool").Should().Be("webfetch");
        failed.Str("text").Should().StartWith("Error: Could not fetch http://127.0.0.1:9/secret").And.Contain("private or internal");
        frames.Select(f => f.Type).Should().NotContain("tool.called");
    }

    [Fact]
    public void A_search_matches_whole_words_and_their_endings_and_leaves_out_the_ones_that_say_nothing()
    {
        var deferred = new DeferredTools(WithDeferred());

        deferred.Search("list the backup of a server", limit: 1).Summary.Should().StartWith("<tool name=\"list_backups\">");
        deferred.Search("up to a day", limit: 5).Summary.Should().StartWith("<tool name=\"set_motd\">").And.NotContain("<tool name=\"list_backups\">");
        deferred.Search("something to do with a", limit: 5).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task Fetching_with_no_url_asks_for_one()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("webfetch", """{"url":""}""")), Steps.Say("Hm."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("needs a url");
    }
}
