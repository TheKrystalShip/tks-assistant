using System.Net;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>The harness's ask_question as the plugin's client meets it: the frame relayed, the answers passed back.</summary>
public class QuestionTests
{
    private const string Asked = """
        {"questions":[{"question":"Which kind of film tonight?","header":"Genre","options":[
          {"label":"Thriller (Recommended)","description":"Tense, short."},{"label":"Comedy"}],"multiple":true}]}
        """;

    [Fact]
    public async Task The_question_frame_is_relayed_with_its_questions_and_the_turn_ends_after_it()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("ask_question", Asked)), Steps.Say("Never written."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "find me something");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().ContainInOrder("turn.admitted", "question", "tool.success", "turn.final");
        frames.Select(f => f.Event).Should().NotContain("text.delta");
        var question = frames.Single(f => f.Event == "question");
        question.Id.Should().NotBeNull();
        question.Str("callId").Should().Be(frames.Single(f => f.Event == "tool.success").Str("callId"));
        var first = question.Data.GetProperty("questions")[0];
        first.GetProperty("question").GetString().Should().Be("Which kind of film tonight?");
        first.GetProperty("header").GetString().Should().Be("Genre");
        first.GetProperty("multiple").GetBoolean().Should().BeTrue();
        first.GetProperty("custom").GetBoolean().Should().BeTrue();
        first.GetProperty("options")[0].GetProperty("label").GetString().Should().Be("Thriller (Recommended)");
        first.GetProperty("options")[0].GetProperty("description").GetString().Should().Be("Tense, short.");
        frames.Last().Str("text").Should().BeEmpty();
        fx.Scheduler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Answers_on_the_turn_route_reach_the_model_and_the_prompt_may_be_absent()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("A thriller, then."));

        await using var stream = await fx.TurnAsync(
            fx.Browser(), prompt: null, answers: new[]
            {
                new { header = "Genre", question = "Which kind of film tonight?", labels = new[] { "Thriller (Recommended)", "Comedy" }, text = "nothing gory" },
            });
        var frames = await stream.ReadToEndAsync();

        frames.Last().Event.Should().Be("turn.final");
        fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().StartWith("Answers: Genre: Thriller (Recommended), Comedy, nothing gory\n\n");
    }

    [Fact]
    public async Task A_turn_with_neither_a_prompt_nor_answers_is_refused()
    {
        await using var fx = await new PluginFixture().StartAsync();

        await using var stream = await fx.TurnAsync(fx.Browser(), prompt: null);

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
    }
}
