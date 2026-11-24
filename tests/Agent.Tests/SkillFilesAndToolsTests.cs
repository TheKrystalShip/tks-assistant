using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>A skill's reference files by bare name, and the tools that come with a skill.</summary>
public sealed class SkillFilesAndToolsTests
{
    private static ProfileSkill Guide(params string[] paths) => TestProfile.Skill("backup-guide", "Back up first.") with
    {
        References = paths.ToDictionary(p => p, p => $"content of {p}"),
    };

    private static LlmToolCall Use(string name, string? file = null) => LlmToolCall.Create(
        SkillTools.Tool,
        file is null
            ? new Dictionary<string, string?> { ["name"] = name }
            : new Dictionary<string, string?> { ["name"] = name, ["file"] = file });

    private static Task<ToolOutput> Run(SkillTools tools, LlmToolCall call) => tools.ExecuteAsync(call);

    // ---- reference files by name --------------------------------------------------------------

    [Theory]
    [InlineData("restore.md", "references/restore.md")]
    [InlineData("references/restore.md", "references/restore.md")]
    [InlineData("RESTORE.MD", "references/restore.md")]
    [InlineData("notes.md", "notes.md")]
    [InlineData("deep.md", "references/sub/deep.md")]
    [InlineData("sub/deep.md", "references/sub/deep.md")]
    public async Task ABareNameOrAPath_ResolvesToTheOneFileItNames(string asked, string expected)
    {
        var tools = new SkillTools([Guide("references/restore.md", "notes.md", "references/sub/deep.md")]);

        var output = await Run(tools, Use("backup-guide", asked));

        output.IsError.Should().BeFalse();
        output.Summary.Should().Be($"content of {expected}");
    }

    [Fact]
    public async Task ANameThatMatchesTwoFiles_ListsThemAndLoadsNeither()
    {
        var tools = new SkillTools([Guide("references/a/notes.md", "references/b/notes.md")]);

        var output = await Run(tools, Use("backup-guide", "notes.md"));

        output.IsError.Should().BeTrue();
        output.Summary.Should().Contain("more than one file").And.Contain("references/a/notes.md").And.Contain("references/b/notes.md");
    }

    [Fact]
    public async Task AMissingName_ListsTheSkillsFiles()
    {
        var tools = new SkillTools([Guide("references/restore.md", "references/prune.md")]);

        var output = await Run(tools, Use("backup-guide", "nothing.md"));

        output.IsError.Should().BeTrue();
        output.Summary.Should().Contain("no reference file 'nothing.md'")
            .And.Contain("references/prune.md").And.Contain("references/restore.md");
    }

    [Fact]
    public async Task ABareNameLoadedTwice_IsAStubTheSecondTime()
    {
        var tools = new SkillTools([Guide("references/restore.md")]);

        await Run(tools, Use("backup-guide", "restore.md"));
        var again = await Run(tools, Use("backup-guide", "references/restore.md"));

        again.Summary.Should().Contain("already loaded").And.Contain("references/restore.md");
    }

    // ---- tools that come with a skill ---------------------------------------------------------

    [Fact]
    public async Task ASkillLoadedAgain_IsARepeat()
    {
        var skill = TestProfile.Skill("secretary", "Read the calendar.") with { AllowedTools = ["list_day", "find_event"] };
        var tools = new SkillTools([skill]);

        (await Run(tools, Use("secretary"))).Repeat.Should().BeFalse();
        var again = await Run(tools, Use("secretary"));

        again.Repeat.Should().BeTrue();
        again.Summary.Should().Contain("already loaded");
    }

    [Fact]
    public async Task ASkillsAttachment_FollowsItsInstructionsInsideASkillToolsBlock()
    {
        var skill = Guide() with { AllowedTools = ["restore_backup"] };
        var tools = new SkillTools([skill], attach: s => $"<tool name=\"{s.AllowedTools![0]}\">described</tool>");

        var output = await Run(tools, Use("backup-guide"));

        output.Summary.Should().StartWith("<skill_content name=\"backup-guide\">")
            .And.Contain("</skill_content>\n<skill_tools>\n<tool name=\"restore_backup\">described</tool>\n</skill_tools>");
    }

    [Fact]
    public async Task NothingIsAttached_ToAFile_ToAStub_OrWhenTheHostHasNothingToAdd()
    {
        var calls = 0;
        var skill = Guide("references/a.md") with { AllowedTools = ["t"] };
        var tools = new SkillTools([skill], attach: _ => ++calls == 1 ? null : "later");

        var file = await Run(tools, Use("backup-guide", "a.md"));
        var first = await Run(tools, Use("backup-guide"));
        var second = await Run(tools, Use("backup-guide"));

        file.Summary.Should().NotContain("skill_tools");
        first.Summary.Should().NotContain("skill_tools", "the host added nothing");
        second.Summary.Should().Contain("already loaded").And.NotContain("skill_tools");
        calls.Should().Be(1, "the host is asked once per load of the instructions");
    }

    [Fact]
    public async Task ARepeatLoad_AfterAnAttachedLoad_IsStillAStub()
    {
        var skill = Guide() with { AllowedTools = ["restore_backup"] };
        var first = await Run(new SkillTools([skill], attach: _ => "described"), Use("backup-guide"));
        var turn = new ConversationTurnRecord
        {
            ConversationId = "c",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "p",
            SystemPromptHash = "h",
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Tools = [new RecordedToolCall(SkillTools.Tool, ToolArguments.Parse("""{"name":"backup-guide"}"""), first.Summary, 1)],
        };

        var loaded = SkillTools.LoadedIn([turn]);
        var next = await Run(new SkillTools([skill], loaded, attach: _ => "described"), Use("backup-guide"));

        loaded.Should().ContainSingle().Which.Should().NotContain("skill_tools");
        next.Summary.Should().Contain("already loaded");
        SkillTools.SkillsLoadedIn([turn]).Should().Equal("backup-guide");
    }

    [Fact]
    public void OnlyALoadOfTheInstructions_CountsAsALoadedSkill()
    {
        ConversationTurnRecord Turn(string args, bool error = false) => new()
        {
            ConversationId = "c",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "p",
            SystemPromptHash = "h",
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Tools = [new RecordedToolCall(SkillTools.Tool, ToolArguments.Parse(args), "x", 1, IsError: error)],
        };

        SkillTools.SkillsLoadedIn([
            Turn("""{"name":"a"}"""),
            Turn("""{"name":"b","file":"x.md"}"""),
            Turn("""{"name":"c"}""", error: true),
        ]).Should().Equal("a");
    }

    // ---- registration -------------------------------------------------------------------------

    private static IReadOnlyList<string> Validate(PluginProfile profile) =>
        ProfileValidator.Validate(profile, new HashSet<string> { "remember", "forget", "use_skill" });

    [Fact]
    public void AllowedTools_MustBeToolsOfTheProfile()
    {
        var profile = TestProfile.Sample(
            tools: [TestProfile.Tool("restore_backup"), TestProfile.Tool("list_backups")],
            skills: [TestProfile.Skill("backup-guide") with { AllowedTools = ["restore_backup", "teleport", "list_backups"] }]);

        Validate(profile).Should().ContainSingle()
            .Which.Should().Contain("skill 'backup-guide'").And.Contain("'teleport'").And.Contain("not a tool of the profile");
    }

    [Fact]
    public void ASkillWithKnownAllowedTools_IsAccepted_AndOneWithNoneHashesAsBefore()
    {
        var plain = TestProfile.Sample(skills: [TestProfile.Skill("backup-guide")]);
        var listed = TestProfile.Sample(
            tools: [TestProfile.Tool("restore_backup")],
            skills: [TestProfile.Skill("backup-guide") with { AllowedTools = ["restore_backup"] }]);

        Validate(listed).Should().BeEmpty();
        plain.ToJson().Should().NotContain("allowedTools");
        listed.ToJson().Should().Contain("allowedTools");
    }
}
