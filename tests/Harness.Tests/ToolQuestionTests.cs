using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What a plugin's tool keeps with its question, as the tests write it.</summary>
public sealed record ModResume(string Mod, bool Required);

[JsonSerializable(typeof(ModResume))]
internal sealed partial class ModJson : JsonSerializerContext;

/// <summary>
/// A plugin's tool asks the person: the question frame, the end of the turn, the answers going back to the
/// tool in the next turn, and the lapse when the person writes something else.
/// </summary>
public class ToolQuestionTests
{
    private const string Arguments = """{"name":"factorio"}""";

    private static ToolAsk Ask(int options = 2) => new()
    {
        Questions =
        [
            new AskedQuestion
            {
                Question = "Which mod?",
                Header = "Mod",
                Options = [.. Enumerable.Range(1, options).Select(i => new QuestionOption { Label = $"Mod {i}" })],
            },
        ],
        Resume = JsonSerializer.SerializeToElement(new ModResume("Mod 1", true), ModJson.Default.ModResume),
    };

    private static readonly QuestionAnswer[] Picked =
        [new() { Header = "Mod", Question = "Which mod?", Labels = ["Mod 2"] }];

    private static async Task<(HarnessFixture Fx, string Hash, List<Frame> Frames)> AskedAsync()
    {
        var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("install_mod", ToolClasses.Staged)));
        fx.Scheduler.Enqueue(Steps.Call(("install_mod", Arguments)), Steps.Say("This must never be written."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        (await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Ask = Ask() }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        return (fx, hash, before.Concat([called]).Concat(await stream.ReadToEndAsync()).ToList());
    }

    [Fact]
    public async Task A_question_from_a_tool_is_sent_as_the_question_frame_and_ends_the_turn()
    {
        var (fx, _, frames) = await AskedAsync();
        await using var disposing = fx;

        frames.Select(f => f.Type).Should().ContainInOrder("tool.called", "question", "tool.success", "turn.final");
        frames.Select(f => f.Type).Should().NotContain("text.delta");
        fx.Scheduler.Requests.Should().HaveCount(1, "the model is not asked again after the question");
        var question = frames.Single(f => f.Type == "question");
        question.Str("callId").Should().Be(frames.Single(f => f.Type == "tool.called").Str("callId"));
        question.Data.GetProperty("questions")[0].GetProperty("options").GetArrayLength().Should().Be(2);
        var success = frames.Single(f => f.Type == "tool.success");
        success.Str("text").Should().StartWith("Asked the person; nothing has happened yet.")
            .And.Contain("go to the install_mod tool, not to you")
            .And.Contain("1. Mod (one): Mod 1 | Mod 2");
        frames.Last().Str("text").Should().BeEmpty();
    }

    [Fact]
    public async Task The_answers_go_back_to_the_tool_with_its_arguments_and_payload_and_the_model_reports_the_outcome()
    {
        var (fx, hash, _) = await AskedAsync();
        await using var disposing = fx;
        fx.Scheduler.Enqueue(Steps.Say("Installed Mod 2."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", shape: r => r.Answers = Picked);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);

        called.Str("tool").Should().Be("install_mod");
        called.Data.GetProperty("arguments").GetRawText().Should().Be(Arguments);
        called.Data.GetProperty("answers")[0].GetProperty("labels")[0].GetString().Should().Be("Mod 2");
        called.Data.GetProperty("resume").GetProperty("mod").GetString().Should().Be("Mod 1");
        before.Select(f => f.Type).Should().Contain("tool.started");
        fx.Scheduler.Requests.Should().HaveCount(1, "the model is asked only after the tool answered");

        var turnId = before.First().Str("turnId")!;
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "Queued Mod 2." }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().ContainInOrder("tool.success", "text.delta", "turn.final");
        frames.Last().Str("text").Should().Be("Installed Mod 2.");
        var messages = fx.Scheduler.Requests.Last().Messages;
        messages.Single(m => m.ToolCalls is { Count: > 0 } && m.ToolCalls[0].Name.Name == "install_mod")
            .ToolCalls![0].Arguments.GetRawText().Should().Be(Arguments);
        messages.Last(m => m.Role == LlmRole.Tool).Content
            .Should().StartWith("Answers: Mod: Mod 2\nThe install_mod tool took these answers and returned:\nQueued Mod 2.");
    }

    [Fact]
    public async Task A_message_without_answers_leaves_the_question_lapsed_and_the_model_is_told()
    {
        var (fx, hash, _) = await AskedAsync();
        await using var disposing = fx;
        fx.Scheduler.Enqueue(Steps.Say("Sure."));

        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "never mind, what is running?"))
        {
            var frames = await stream.ReadToEndAsync();
            frames.Select(f => f.Type).Should().NotContain("tool.called");
        }

        var messages = fx.Scheduler.Requests.Last().Messages;
        messages.Single(m => m.Role == LlmRole.Tool).Content.Should().StartWith("Asked the person; nothing has happened yet.");
        messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("The questions you put through the install_mod tool were not answered");
    }

    [Fact]
    public async Task A_question_replayed_after_a_lapse_says_it_went_unanswered()
    {
        var (fx, hash, _) = await AskedAsync();
        await using var disposing = fx;
        fx.Scheduler.Enqueue(Steps.Say("Sure."), Steps.Say("Still here."));
        await using (var lapse = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "never mind"))
            await lapse.ReadToEndAsync();

        await using (var later = await fx.OpenTurnAsync(hash, messageId: "m3", prompt: "and now?"))
            await later.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == LlmRole.Tool).Content
            .Should().EndWith("The person did not answer these questions, so nothing was done.");
    }

    [Fact]
    public async Task A_question_outside_the_bounds_is_a_failure_the_model_reads_and_nothing_reaches_the_person()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("install_mod", ToolClasses.Staged)));
        fx.Scheduler.Enqueue(Steps.Call(("install_mod", Arguments)), Steps.Say("Asking differently."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Ask = Ask(options: 1) });
        var frames = before.Concat([called]).Concat(await stream.ReadToEndAsync()).ToList();

        frames.Select(f => f.Type).Should().NotContain("question");
        frames.Single(f => f.Type == "tool.failed").Str("text")
            .Should().Contain("install_mod tool's question was not sent").And.Contain("question 1 has 1 options; give 2 to 6");
        frames.Last().Str("text").Should().Be("Asking differently.");
    }

    [Fact]
    public async Task A_tool_may_ask_again_when_it_is_answered()
    {
        var (fx, hash, _) = await AskedAsync();
        await using var disposing = fx;

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", shape: r => r.Answers = Picked);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Ask = Ask() });
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().ContainInOrder("question", "tool.success", "turn.final");
        fx.Scheduler.Requests.Should().HaveCount(1, "a second question ends the turn as the first did");
        frames.Single(f => f.Type == "tool.success").Str("text").Should().StartWith("Asked the person; nothing has happened yet.");
    }
}
