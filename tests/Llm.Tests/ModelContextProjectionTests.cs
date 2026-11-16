using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

public sealed class ModelContextProjectionTests
{
    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();

    private static ConversationTurnRecord Turn(params RecordedToolCall[] tools) => new()
    {
        ConversationId = "c",
        StartedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = DateTimeOffset.UnixEpoch,
        UserPrompt = "go",
        SystemPromptHash = "h",
        Tools = tools,
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = "done",
    };

    private static RecordedToolCall Call(string name, string summary) =>
        new(new Tool(name), NoArguments, summary, 1);

    [Fact]
    public void AResult_ReplaysAsTheModelReadIt_UnderTheIdItReadItBy()
    {
        var messages = new List<LlmMessage>();
        var call = Call("get_status", "running 27015 and a great deal more") with
        {
            CallId = "tc_4", Read = "running 27015\n[showing lines 1-1 of 2; read on with read_result, call_id \"tc_4\", offset 2]",
        };

        ModelContextProjection.AppendTurn(messages, Turn(call), attributeSpeakers: false);

        var result = messages.Single(m => m.Role == LlmRole.Tool);
        result.Content.Should().Be(call.Read);
        result.ToolCallId.Should().Be("tc_4");
        messages.Single(m => m.ToolCalls is { Count: > 0 }).ToolCalls!.Single().Id.Should().Be("tc_4");
    }

    [Fact]
    public void AResultReadWhole_ReplaysWhole()
    {
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, Turn(Call("get_status", "running 27015") with { CallId = "tc_0" }), attributeSpeakers: false);

        messages.Single(m => m.Role == LlmRole.Tool).Content.Should().Be("running 27015");
    }

    [Fact]
    public void ACallRecordedWithoutTheTextTheModelRead_ReplaysAsThePlaceholder()
    {
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, Turn(Call("get_status", "running 27015")), attributeSpeakers: false);

        messages.Single(m => m.Role == LlmRole.Tool).Content.Should().Be(ModelContextProjection.ReplayedToolResult);
    }

    [Fact]
    public void ASkillResult_ReplaysVerbatim()
    {
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(
            messages, Turn(Call("use_skill", "<skill_content name=\"x\">\nBody\n</skill_content>")), attributeSpeakers: false);

        messages.Single(m => m.Role == LlmRole.Tool).Content.Should().Be("<skill_content name=\"x\">\nBody\n</skill_content>");
    }

    [Fact]
    public void AQuestionResult_RecordedWithoutAnId_ReplaysVerbatim()
    {
        var calls = Enumerable.Range(0, 10).Select(i => Call("get_status", $"r{i}")).Append(Call("ask_question", "ASKED")).ToArray();
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, Turn(calls), attributeSpeakers: false);

        messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).Should().Contain("ASKED");
    }

    [Theory]
    [InlineData("generate_image")]
    [InlineData("view_image")]
    public void APictureToolsResult_RecordedWithoutAnId_ReplaysVerbatim(string tool)
    {
        var calls = Enumerable.Range(0, 10).Select(i => Call("get_status", $"r{i}")).Append(Call(tool, "Generated: image img_1; seed: 42")).ToArray();
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, Turn(calls), attributeSpeakers: false);

        messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).Should().Contain("Generated: image img_1; seed: 42");
    }

    [Fact]
    public void EveryCallOfATurn_Replays()
    {
        var calls = Enumerable.Range(0, 10).Select(i => Call("get_status", $"r{i}") with { CallId = $"tc_{i}" })
            .Append(Call("use_skill", "BODY") with { CallId = "tc_10" }).ToArray();
        var messages = new List<LlmMessage>();

        ModelContextProjection.AppendTurn(messages, Turn(calls), attributeSpeakers: false);

        var results = messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        results.Should().HaveCount(11);
        results.Should().StartWith("r0").And.EndWith("BODY");
        messages.Single(m => m.ToolCalls is { Count: > 0 }).ToolCalls!.Should().HaveCount(11);
    }

    [Fact]
    public void ASchemaProblem_IsNamedByItsPlace()
    {
        ToolSchema.Problems(JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"strng"}}}""").RootElement)
            .Should().ContainSingle().Which.Should().Contain("property 'a'").And.Contain("strng");
        ToolSchema.Problems(JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}""").RootElement)
            .Should().BeEmpty();
        ToolSchema.Problems(JsonDocument.Parse("[]").RootElement).Should().ContainSingle().Which.Should().Contain("JSON object");
        ToolSchema.Problems(JsonDocument.Parse("""{"properties":{}}""").RootElement).Should().ContainSingle()
            .Which.Should().Contain("\"type\": \"object\"");
    }
}
