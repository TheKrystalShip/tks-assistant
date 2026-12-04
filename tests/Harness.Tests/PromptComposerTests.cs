using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Prompts;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Tests;

public sealed class PromptComposerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "prompts-" + Guid.NewGuid().ToString("N"));

    public PromptComposerTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "base.generic.md"), "GENERIC BASE\n");
        File.WriteAllText(Path.Combine(_directory, "base.gemma4-12b.md"), "GEMMA4 12B BASE\n");
        File.WriteAllText(Path.Combine(_directory, "base.gemma4-e2b.md"), "GEMMA4 E2B BASE\n");
        File.WriteAllText(Path.Combine(_directory, "base.qwen3.5-9b.md"), "QWEN3.5 9B BASE\n");
        File.WriteAllText(Path.Combine(_directory, "base.other.md"), "OTHER BASE\n");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private PromptComposer Composer(
        string? family = "gemma4", string? variant = "12b", ModelProfileSettings? overrides = null, int window = 32_768, double? share = null)
    {
        var options = new HarnessOptions { PromptsDirectory = _directory };
        return new PromptComposer(
            Options.Create(options), ModelProfileSource.Of(ModelProfileResolver.Resolve(family, variant, overrides)),
            new BaseToolCatalog(Options.Create(options), Options.Create(new MemoryOptions()), Options.Create(new WebSearchOptions()), Options.Create(new ImageOptions()), Options.Create(new PersonOptions())),
            new ConfiguredContextWindow(Options.Create(new LlmBackendOptions { ContextWindow = window })),
            Options.Create(share is { } given ? new ToolOptions { DeclareDeferredShare = given } : new ToolOptions()),
            Options.Create(new ContextOptions()),
            NullLogger<PromptComposer>.Instance);
    }

    private static PluginProfile Profile() => Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("stop_server", ToolClasses.Write));

    // A profile whose rules deny the schedule tools over every pattern, so it has no cron skill.
    private static PluginProfile WithoutCron(PluginProfile profile) => profile with
    {
        Permissions = [new PermissionRule { Permission = "schedule_*", Pattern = "*", Action = PermissionActions.Deny }],
    };

    [Fact]
    public void The_same_profile_and_model_compose_to_the_same_bytes()
    {
        var first = Composer().Compose(Profile());
        var second = Composer().Compose(Profile());

        second.SystemPrompt.Should().Be(first.SystemPrompt);
        second.Tools.Select(t => t.Name).Should().Equal(first.Tools.Select(t => t.Name));
    }

    [Fact]
    public void The_prompt_is_the_base_then_the_plugin_then_the_skills()
    {
        var profile = Profile() with
        {
            Skills =
            [
                new ProfileSkill { Name = "zeta", Description = "Last.", Body = "z" },
                new ProfileSkill { Name = "alpha", Description = "First.", Body = "a" },
            ],
        };

        var composed = Composer().Compose(profile);

        composed.SystemPrompt.Should().StartWith(
            "GEMMA4 12B BASE\n\n" + SteerMarker.Note + "\n\n<plugin name=\"kgsm\">\nYou manage game servers.\n</plugin>\n\n");
        composed.SystemPrompt.Should().EndWith("</available_skills>");
        composed.SystemPrompt.IndexOf("alpha", StringComparison.Ordinal)
            .Should().BeLessThan(composed.SystemPrompt.IndexOf("zeta", StringComparison.Ordinal));
    }

    [Fact]
    public void The_part_lengths_add_up_to_the_prompt_and_each_part_is_the_text_it_names()
    {
        var profile = Profile() with { Skills = [new ProfileSkill { Name = "alpha", Description = "First.", Body = "a" }] };

        var composed = Composer().Compose(profile);

        var parts = composed.Parts;
        (parts.Base + parts.Product + parts.Skills).Should().Be(composed.SystemPrompt.Length);
        composed.SystemPrompt[..parts.Base].Should().Be("GEMMA4 12B BASE\n\n" + SteerMarker.Note);
        composed.SystemPrompt.Substring(parts.Base, parts.Product).Should().Be("\n\n<plugin name=\"kgsm\">\nYou manage game servers.\n</plugin>");
        composed.SystemPrompt[(parts.Base + parts.Product)..].Should().StartWith("\n\n").And.EndWith("</available_skills>");
        composed.Tools.Skip(composed.BaseToolCount).Select(t => t.Name).Should().Equal("get_status", "stop_server");
    }

    [Fact]
    public void A_profile_without_an_appendix_or_any_skill_is_the_base_and_the_steering_note_alone()
    {
        var composed = Composer().Compose(WithoutCron(Profile() with { PromptAppendix = "  " }));

        composed.SystemPrompt.Should().Be("GEMMA4 12B BASE\n\n" + SteerMarker.Note);
    }

    [Theory]
    [InlineData("gemma4", "12b", "base.gemma4-12b.md", "GEMMA4 12B BASE")]
    [InlineData("gemma4", "e2b", "base.gemma4-e2b.md", "GEMMA4 E2B BASE")]
    [InlineData("qwen3.5", "9b", "base.qwen3.5-9b.md", "QWEN3.5 9B BASE")]
    [InlineData(null, null, "base.generic.md", "GENERIC BASE")]
    [InlineData("gemma4", null, "base.generic.md", "GENERIC BASE")]
    public void The_base_prompt_is_the_one_the_model_profile_names(string? family, string? variant, string file, string text)
    {
        var composed = Composer(family, variant).Compose(Profile());

        composed.BasePromptFile.Should().Be(file);
        composed.SystemPrompt.Should().StartWith(text);
    }

    [Fact]
    public void A_hosts_override_names_another_base_prompt()
    {
        Composer(overrides: new ModelProfileSettings { BasePrompt = "base.other.md" }).Compose(Profile())
            .SystemPrompt.Should().StartWith("OTHER BASE");
    }

    [Fact]
    public void Tools_are_the_base_tools_then_every_one_of_the_profiles_in_its_order()
    {
        var profile = Profile() with
        {
            Tools =
            [
                Profiles.Tool("zeta"),
                Profiles.Tool("alpha"),
                new ProfileTool { Name = "hidden", Description = "d", Parameters = Profiles.Schema(), Deferred = true },
            ],
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "b" }],
        };

        var composed = Composer().Compose(profile);

        composed.Tools.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read", "grep", "glob", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent", "tool_search", "tool_describe", "use_skill", "zeta", "alpha", "hidden");
    }

    // A deferred tool whose declaration is 300 characters: 100 tokens at the default ratio. The profile has no cron
    // skill, so its deferred tools are these alone.
    private static PluginProfile WithDeferred(int tools)
    {
        var description = new string('d', 300 - "deferred_0".Length - Profiles.Schema().GetRawText().Length);
        return WithoutCron(Profile()) with
        {
            Tools =
            [
                Profiles.Tool("get_status"),
                .. Enumerable.Range(0, tools).Select(i => new ProfileTool
                {
                    Name = $"deferred_{i}", Description = description, Parameters = Profiles.Schema(), Deferred = true,
                }),
            ],
        };
    }

    [Fact]
    public void Deferred_tools_within_the_share_of_the_window_are_declared_and_no_bridge_is_offered()
    {
        // Ten tools of 100 tokens are exactly a tenth of a 10,000-token window.
        var composer = Composer(window: 10_000, share: 0.1);

        composer.DeferredTokens(WithDeferred(10)).Should().Be(1_000);
        var composed = composer.Compose(WithDeferred(10));

        composed.Tools.Select(t => t.Name).Should().Contain("deferred_9").And.NotContain(ToolBridge.Name);
        composed.Bridged.Should().BeEmpty();
    }

    [Fact]
    public void Deferred_tools_past_the_share_of_the_window_are_left_out_and_reached_through_the_bridge()
    {
        var composed = Composer(window: 10_000, share: 0.1).Compose(WithDeferred(11));

        composed.Tools.Select(t => t.Name).Should().NotContain(n => n.StartsWith("deferred_"))
            .And.ContainInOrder("tool_describe", ToolBridge.Name, "get_status");
        composed.Bridged.Select(t => t.Name).Should().Equal(Enumerable.Range(0, 11).Select(i => $"deferred_{i}"));
    }

    [Fact]
    public void A_profiles_prompt_is_the_same_on_one_window_and_composed_again_when_the_window_moves_its_tools_across_the_share()
    {
        var prompts = Composer(share: 0.1).For(WithDeferred(11));

        prompts.On(16_384).Should().BeSameAs(prompts.On(16_384));
        prompts.On(16_384).Bridged.Should().BeEmpty();
        prompts.On(8_192).Bridged.Should().HaveCount(11);
        prompts.On(8_192).Tools.Select(t => t.Name).Should().Contain(ToolBridge.Name);
    }

    [Fact]
    public void A_profile_without_skills_whose_rules_deny_every_schedule_tool_has_no_cron_and_is_not_offered_use_skill()
    {
        var composed = Composer().Compose(WithoutCron(Profile()));

        composed.Tools.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read", "grep", "glob", "todowrite", "subagent", "get_status", "stop_server");
        composed.SystemPrompt.Should().NotContain("available_skills");
    }

    // ---- the cron skill -----------------------------------------------------------------------

    [Fact]
    public void The_skills_catalog_lists_cron_beside_the_profiles_own_skills()
    {
        var profile = Profile() with { Skills = [new ProfileSkill { Name = "alpha", Description = "First.", Body = "a" }] };

        var composed = Composer().Compose(profile);

        composed.SystemPrompt.Should().Contain("<skill><name>alpha</name>")
            .And.Contain("<skill><name>cron</name><description>The assistant's own scheduled jobs:");
        composed.Tools.Single(t => t.Name == "use_skill").ParametersSchema.GetRawText().Should().Contain("\"alpha\"").And.Contain("\"cron\"");
    }

    [Fact]
    public void The_cron_skills_tools_count_among_the_deferred_tools_and_are_declared_within_the_share()
    {
        var composer = Composer(window: 32_768, share: 0.1);
        var cron = (int)Math.Ceiling(HarnessSkills.CronTools(Profile()).Sum(TokenCalibration.Characters) / new ContextOptions().CharsPerToken);

        composer.DeferredTokens(Profile()).Should().Be(cron);
        var composed = composer.Compose(Profile());

        composed.Tools.Select(t => t.Name).Should().ContainInOrder("todowrite", "schedule_create", "schedule_list", "schedule_remove", "subagent")
            .And.NotContain(ToolBridge.Name);
        composed.Bridged.Should().BeEmpty();
    }

    [Fact]
    public void Past_the_share_the_cron_skills_tools_are_left_out_and_reached_through_the_bridge()
    {
        var composed = Composer(window: 1_000, share: 0.1).Compose(Profile());

        composed.Tools.Select(t => t.Name).Should().NotContain(n => n.StartsWith("schedule_"))
            .And.ContainInOrder("subagent", "tool_search", "tool_describe", "use_skill", ToolBridge.Name, "get_status");
        composed.Bridged.Select(t => t.Name).Should().Equal("schedule_create", "schedule_list", "schedule_remove");
    }

    [Fact]
    public void A_tools_result_limit_reaches_its_definition()
    {
        var profile = Profile() with
        {
            Tools = [new ProfileTool { Name = "list_all", Description = "d", Parameters = Profiles.Schema(), ResultLimit = 4000 }],
        };

        Composer().Compose(profile).Tools.Single(t => t.Name == "list_all").ResultLimit.Should().Be(4000);
    }

    [Fact]
    public void A_missing_base_prompt_is_reported()
    {
        File.Delete(Path.Combine(_directory, "base.gemma4-12b.md"));

        var compose = () => Composer().Compose(Profile());

        compose.Should().Throw<AssistantTextUnavailableException>().WithMessage("*base.gemma4-12b.md*");
    }
}
