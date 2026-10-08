using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

public sealed class SkillTests
{
    private static ProfileSkill WithReferences() => TestProfile.Skill("world-edit", "Edit worlds carefully.") with
    {
        References = new Dictionary<string, string> { ["refs/b.md"] = "Bravo", ["a.md"] = "Alpha" },
    };

    private static LlmToolCall Use(string name, string? file = null) => LlmToolCall.Create(
        SkillTools.Tool,
        file is null
            ? new Dictionary<string, string?> { ["name"] = name }
            : new Dictionary<string, string?> { ["name"] = name, ["file"] = file });

    private static async Task<ToolOutput> Run(SkillTools tools, LlmToolCall call) => await tools.ExecuteAsync(call);

    [Fact]
    public void TheCatalog_IsSortedByName_UnderTheLeadIn()
    {
        var catalog = SkillCatalog.Render(
        [
            TestProfile.Skill("zeta") with { Description = "Last." },
            TestProfile.Skill("alpha") with { Description = "First & <best>." },
        ]);

        catalog.Should().Be(
            "Use the use_skill tool to load a skill when a task matches its description.\n"
            + "<available_skills>\n"
            + "<skill><name>alpha</name><description>First &amp; &lt;best&gt;.</description></skill>\n"
            + "<skill><name>zeta</name><description>Last.</description></skill>\n"
            + "</available_skills>");
    }

    [Fact]
    public void TheCatalog_IsTheSameBytes_WhateverOrderThePluginListsThem()
    {
        var a = TestProfile.Skill("a");
        var b = TestProfile.Skill("b");

        SkillCatalog.Render([a, b]).Should().Be(SkillCatalog.Render([b, a]));
    }

    [Fact]
    public void NoSkills_RenderNothing()
    {
        SkillCatalog.Render([]).Should().BeEmpty();
    }

    [Fact]
    public async Task LoadingASkill_ReturnsItsBody_InASkillContentBlock()
    {
        var tools = new SkillTools([TestProfile.Skill("backup-guide", "Step one.\nStep two.")]);

        var output = await Run(tools, Use("backup-guide"));

        output.IsError.Should().BeFalse();
        output.Summary.Should().Be("<skill_content name=\"backup-guide\">\nStep one.\nStep two.\n</skill_content>");
    }

    [Fact]
    public async Task ASkillWithReferences_ListsThemInTheBlock()
    {
        var output = await Run(new SkillTools([WithReferences()]), Use("world-edit"));

        output.Summary.Should().StartWith("<skill_content name=\"world-edit\">\nEdit worlds carefully.\n")
            .And.Contain("Reference files: a.md, refs/b.md.")
            .And.EndWith("</skill_content>");
    }

    [Fact]
    public async Task AReferenceFile_IsReturnedAsItsContent()
    {
        var tools = new SkillTools([WithReferences()]);

        (await Run(tools, Use("world-edit", "refs/b.md"))).Summary.Should().Be("Bravo");
    }

    [Fact]
    public async Task AnUnknownSkill_ListsTheNamesThatExist()
    {
        var tools = new SkillTools([TestProfile.Skill("zeta"), TestProfile.Skill("alpha")]);

        var output = await Run(tools, Use("missing"));

        output.IsError.Should().BeTrue();
        output.Summary.Should().Be("Error: There is no skill named 'missing'. Available skills: alpha, zeta.");
    }

    [Fact]
    public async Task AnUnknownReferenceFile_ListsTheFilesThatExist()
    {
        var tools = new SkillTools([WithReferences(), TestProfile.Skill("plain")]);

        (await Run(tools, Use("world-edit", "nope.md"))).Summary
            .Should().Contain("no reference file 'nope.md'").And.Contain("a.md, refs/b.md");
        (await Run(tools, Use("plain", "x.md"))).Summary.Should().Contain("no reference files");
    }

    [Fact]
    public async Task AMissingName_IsAnError_NotAThrow()
    {
        var output = await new SkillTools([TestProfile.Skill()]).ExecuteAsync(LlmToolCall.Create(SkillTools.Tool));

        output.IsError.Should().BeTrue();
        output.Summary.Should().Contain("needs a skill name").And.Contain("backup-guide");
    }

    [Fact]
    public async Task ARepeatLoad_OfAnUnchangedSkill_ReturnsAStub()
    {
        var tools = new SkillTools([TestProfile.Skill("backup-guide", "A long body.")]);

        var first = await Run(tools, Use("backup-guide"));
        var second = await Run(tools, Use("backup-guide"));

        first.Summary.Should().Contain("A long body.");
        second.Summary.Should().Be("Skill 'backup-guide' is already loaded above; its instructions are earlier in this conversation.");
        second.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task ARepeatLoad_OfAReferenceFile_ReturnsAStub()
    {
        var tools = new SkillTools([WithReferences()]);

        await Run(tools, Use("world-edit", "a.md"));

        (await Run(tools, Use("world-edit", "a.md"))).Summary.Should().Contain("already loaded above");
        (await Run(tools, Use("world-edit", "refs/b.md"))).Summary.Should().Be("Bravo");
    }

    [Fact]
    public async Task ASkillLoadedInAnEarlierTurn_StillInContext_ReturnsAStub()
    {
        var skill = TestProfile.Skill("backup-guide", "A long body.");
        var earlier = await Run(new SkillTools([skill]), Use("backup-guide"));
        var turn = Turn(new RecordedToolCall(SkillTools.Tool, Use("backup-guide").Arguments, earlier.Summary, 1));

        var tools = new SkillTools([skill], SkillTools.LoadedIn([turn]));

        (await Run(tools, Use("backup-guide"))).Summary.Should().Contain("already loaded above");
    }

    [Fact]
    public async Task ASkillWhoseBodyChanged_LoadsAgain()
    {
        var earlier = await Run(new SkillTools([TestProfile.Skill("backup-guide", "Old body.")]), Use("backup-guide"));
        var turn = Turn(new RecordedToolCall(SkillTools.Tool, Use("backup-guide").Arguments, earlier.Summary, 1));

        var tools = new SkillTools([TestProfile.Skill("backup-guide", "New body.")], SkillTools.LoadedIn([turn]));

        (await Run(tools, Use("backup-guide"))).Summary.Should().Contain("New body.");
    }

    [Fact]
    public async Task ASkillNoLongerInContext_LoadsAgain()
    {
        // After a compaction checkpoint the folded turns are not among those passed in.
        var tools = new SkillTools([TestProfile.Skill("backup-guide", "A long body.")], SkillTools.LoadedIn([]));

        (await Run(tools, Use("backup-guide"))).Summary.Should().Contain("A long body.");
    }

    [Fact]
    public void AFailedLoad_IsNotCountedAsLoaded()
    {
        var turn = Turn(new RecordedToolCall(SkillTools.Tool, Use("x").Arguments, "Error: no", 1, IsError: true));

        SkillTools.LoadedIn([turn]).Should().BeEmpty();
    }

    [Fact]
    public void TheDefinition_OffersNameAndAnOptionalFile()
    {
        var parameters = SkillTools.Definition.Parameters;

        SkillTools.Definition.Name.Should().Be("use_skill");
        parameters.Select(p => (p.Name, p.Required)).Should().Equal(("name", true), ("file", false));
    }

    [Fact]
    public void ASkillResult_IsReplayedVerbatim_AndOtherResultsAreNot()
    {
        var turn = Turn(
            new RecordedToolCall(new Tool("get_status"), Use("a").Arguments, "Status: running", 1),
            new RecordedToolCall(SkillTools.Tool, Use("backup-guide").Arguments, "<skill_content name=\"backup-guide\">\nBody\n</skill_content>", 1));
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, turn, attributeSpeakers: false);

        var results = messages.Where(m => m.Role == LlmRole.Tool).ToList();
        results[0].Content.Should().StartWith("(from an earlier turn");
        results[1].Content.Should().Be("<skill_content name=\"backup-guide\">\nBody\n</skill_content>");
    }

    private static ConversationTurnRecord Turn(params RecordedToolCall[] tools) => new()
    {
        ConversationId = "c",
        StartedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = DateTimeOffset.UnixEpoch,
        UserPrompt = "load it",
        SystemPromptHash = "h",
        Tools = tools,
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = "done",
    };
}
