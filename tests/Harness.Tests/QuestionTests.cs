using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>ask_question: the frame, the end of the turn, the record, the answers and the bounds.</summary>
public class QuestionTests
{
    private const string TwoQuestions = """
        {"questions":[
          {"question":"Which kind of film tonight?","header":"Genre","options":[
            {"label":"Thriller (Recommended)","description":"Tense, short."},{"label":"Comedy"},{"label":"Drama"}]},
          {"question":"Which decades?","header":"Decade","multiple":true,"custom":false,"options":[
            {"label":"1970s"},{"label":"1990s"},{"label":"2010s"}]}]}
        """;

    private sealed record Asked(List<Frame> Frames, HarnessFixture Fx, string Hash) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fx.DisposeAsync();
    }

    private static async Task<Asked> AskAsync(string arguments)
    {
        var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("ask_question", arguments)), Steps.Say("This must never be written."));
        await using var stream = await fx.OpenTurnAsync(hash);
        return new Asked(await stream.ReadToEndAsync(), fx, hash);
    }

    // ---- the frame and the end of the turn ----------------------------------------------------

    [Fact]
    public async Task The_questions_are_sent_as_a_question_frame_and_the_turn_ends_with_no_model_text_after_it()
    {
        await using var run = await AskAsync(TwoQuestions);
        var (frames, fx) = (run.Frames, run.Fx);

        frames.Select(f => f.Type).Should().ContainInOrder("turn.admitted", "question", "tool.success", "turn.final");
        frames.Select(f => f.Type).Should().NotContain("text.delta").And.NotContain("tool.called");
        fx.Scheduler.Requests.Should().HaveCount(1, "the model is not asked again after the questions");

        var question = frames.Single(f => f.Type == "question");
        question.Str("callId").Should().NotBeNullOrEmpty();
        var asked = question.Data.GetProperty("questions");
        asked.GetArrayLength().Should().Be(2);
        var first = asked[0];
        first.GetProperty("question").GetString().Should().Be("Which kind of film tonight?");
        first.GetProperty("header").GetString().Should().Be("Genre");
        first.GetProperty("multiple").GetBoolean().Should().BeFalse("one pick is the default");
        first.GetProperty("custom").GetBoolean().Should().BeTrue("a written answer is allowed by default");
        first.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetString())
            .Should().Equal("Thriller (Recommended)", "Comedy", "Drama");
        first.GetProperty("options")[0].GetProperty("description").GetString().Should().Be("Tense, short.");
        first.GetProperty("options")[1].TryGetProperty("description", out _).Should().BeFalse();
        asked[1].GetProperty("multiple").GetBoolean().Should().BeTrue();
        asked[1].GetProperty("custom").GetBoolean().Should().BeFalse();
        asked[1].TryGetProperty("header", out var header).Should().BeTrue();
        header.GetString().Should().Be("Decade");

        var call = frames.Single(f => f.Type == "tool.success");
        call.Str("callId").Should().Be(question.Str("callId"));
        call.Str("tool").Should().Be("ask_question");
        frames.Last().Str("text").Should().BeEmpty("the turn wrote no reply");
    }

    [Fact]
    public async Task A_header_that_is_absent_is_omitted_from_the_frame()
    {
        await using var run = await AskAsync(
            """{"questions":[{"question":"Tea or coffee?","options":[{"label":"Tea"},{"label":"Coffee"}]}]}""");

        var asked = run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0];
        asked.TryGetProperty("header", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_question_beside_another_call_still_ends_the_turn_after_the_other_call_finishes()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Scheduler.Enqueue(
            Steps.Call(
                ("get_status", """{"name":"terraria"}"""),
                ("ask_question", """{"questions":[{"question":"Tea or coffee?","options":[{"label":"Tea"},{"label":"Coffee"}]}]}""")),
            Steps.Say("This must never be written."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "running" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var frames = before.Concat([called]).Concat(await stream.ReadToEndAsync()).ToList();

        frames.Select(f => f.Type).Should().Contain("question").And.NotContain("text.delta");
        frames.Count(f => f.Type == "tool.success").Should().Be(2);
        frames.Last().Type.Should().Be("turn.final");
        frames.Last().Str("text").Should().BeEmpty();
        fx.Scheduler.Requests.Should().HaveCount(1);
    }

    // ---- the record ---------------------------------------------------------------------------

    [Fact]
    public async Task The_conversation_records_the_questions_so_the_next_turn_sees_them()
    {
        await using var run = await AskAsync(TwoQuestions);
        var fx = run.Fx;
        fx.Scheduler.Enqueue(Steps.Say("A thriller from the nineties, then."));

        await using (var next = await fx.OpenTurnAsync(run.Hash, messageId: "m2", prompt: "thriller, 1990s"))
            await next.ReadToEndAsync();

        var messages = fx.Scheduler.Requests.Last().Messages;
        var call = messages.Single(m => m.ToolCalls is { Count: > 0 });
        call.ToolCalls![0].Name.Name.Should().Be("ask_question");
        call.ToolCalls[0].Arguments.GetRawText().Should().Contain("Which kind of film tonight?");
        var result = messages.Single(m => m.Role == LlmRole.Tool).Content;
        result.Should().Contain("1. Genre (one): Thriller (Recommended) | Comedy | Drama")
            .And.Contain("2. Decade (any number): 1970s | 1990s | 2010s")
            .And.Contain("answers arrive as their next message");
    }

    // ---- the answers --------------------------------------------------------------------------

    [Fact]
    public async Task Answers_are_written_into_the_next_user_message_and_may_come_with_an_empty_prompt()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Noted."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "", shape: r => r.Answers =
        [
            new QuestionAnswer { Header = "Genre", Question = "Which kind of film tonight?", Labels = ["Thriller (Recommended)"] },
            new QuestionAnswer { Question = "Which decades?", Labels = ["1990s", "2010s"], Text = "and anything Korean" },
        ]))
        {
            var frames = await stream.ReadToEndAsync();
            frames.Last().Type.Should().Be("turn.final");
        }

        var user = fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content;
        user.Should().StartWith(
            "Answers: Genre: Thriller (Recommended); Which decades?: 1990s, 2010s, and anything Korean\n\n<system-reminder>");
    }

    [Fact]
    public async Task A_prompt_with_answers_leads_the_message()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Noted."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "Surprise me.", shape: r => r.Answers =
            [new QuestionAnswer { Header = "Genre", Question = "q", Text = "whatever is short" }]))
            await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().StartWith("Surprise me.\n\nAnswers: Genre: whatever is short\n\n");
    }

    [Fact]
    public void The_rendering_is_deterministic_on_one_line_and_leaves_a_plain_message_alone()
    {
        IReadOnlyList<QuestionAnswer> answers =
        [
            new() { Header = "Mood", Question = "q", Labels = ["Calm", "Bright"] },
            new() { Question = "Why?\nBecause", Labels = [], Text = "line one\nline two; x" },
        ];

        var once = AnswerText.Of(" go ", answers);

        once.Should().Be("go\n\nAnswers: Mood: Calm, Bright; Why? Because: line one line two; x");
        AnswerText.Of(" go ", answers).Should().Be(once);
        AnswerText.Of(" go ", null).Should().Be("go");
        AnswerText.Of("go", []).Should().Be("go");
        AnswerText.Of("", answers).Should().StartWith("Answers: ");
    }

    [Fact]
    public async Task A_turn_with_neither_prompt_nor_answers_is_refused_and_so_is_an_answer_with_nothing_in_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var none = await fx.OpenTurnAsync(hash, prompt: " ");
        none.Status.Should().Be(HttpStatusCode.BadRequest);

        await using var empty = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "",
            shape: r => r.Answers = [new QuestionAnswer { Header = "Genre" }]);
        empty.Status.Should().Be(HttpStatusCode.BadRequest);
        var body = await empty.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Problems.Should().ContainSingle().Which.Should().Contain("answers[0]").And.Contain("label or text");
    }

    // ---- the bounds ---------------------------------------------------------------------------

    private static string Question(int options)
    {
        var labels = Enumerable.Range(1, options).Select(i => "{\"label\":\"Choice " + i + "\"}");
        return "{\"question\":\"Pick one\",\"options\":[" + string.Join(",", labels) + "]}";
    }

    [Theory]
    [InlineData("""{"questions":[]}""", "there are 0 questions; ask 1 to 4")]
    [InlineData("""{"questions":[Q,Q,Q,Q,Q]}""", "there are 5 questions; ask 1 to 4")]
    [InlineData("""{"questions":[O1]}""", "question 1 has 1 options; give 2 to 6")]
    [InlineData("""{"questions":[O7]}""", "question 1 has 7 options; give 2 to 6")]
    [InlineData("""{"questions":[{"question":"Which?","multi":true,"options":[{"label":"a"},{"label":"b"}]}]}""",
        "question 1 has a field \"multi\" ask_question does not take; its fields are question, header, options, multiple, custom")]
    [InlineData("""{"questions":[{"question":"Which?","options":[{"label":"a","hint":"x"},{"label":"b"}]}]}""",
        "option 1 of question 1 has a field \"hint\" ask_question does not take; its fields are label, description")]
    public async Task A_set_out_of_bounds_is_refused_with_a_message_the_model_can_act_on(string template, string expected)
    {
        var arguments = template
            .Replace("Q", Question(2), StringComparison.Ordinal)
            .Replace("O1", Question(1), StringComparison.Ordinal)
            .Replace("O7", Question(7), StringComparison.Ordinal);
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("ask_question", arguments)), Steps.Say("Then I will pick for you."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("question");
        var failed = frames.Single(f => f.Type == "tool.failed");
        failed.Str("text").Should().Contain("ask_question sent nothing").And.Contain(expected).And.Contain("call it again");
        frames.Last().Str("text").Should().Be("Then I will pick for you.", "a refused ask lets the turn go on");
    }

    [Fact]
    public async Task Empty_labels_repeated_labels_and_long_headers_are_each_named()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("ask_question",
                $$"""{"questions":[{"question":"","header":"{{new string('h', 31)}}","options":[{"label":"A"},{"label":"a"}]},{"question":"Q","options":[{"label":" "},{"label":"B"}]}]}""")),
            Steps.Say("Ok."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var text = frames.Single(f => f.Type == "tool.failed").Str("text")!;
        text.Should().Contain("question 1 has no question text")
            .And.Contain("question 1 has a header of 31 characters; at most 30")
            .And.Contain("question 1 lists the option \"a\" twice")
            .And.Contain("option 1 of question 2 has no label");
    }

    [Fact]
    public async Task The_offered_definition_carries_the_bounds_and_defaults_in_its_schema()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hi."));
        await using (var stream = await fx.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();

        var tool = fx.Scheduler.Requests.Single().Tools!.Single(t => t.Name == "ask_question");

        var questions = tool.ParametersSchema.GetProperty("properties").GetProperty("questions");
        questions.GetProperty("minItems").GetInt32().Should().Be(1);
        questions.GetProperty("maxItems").GetInt32().Should().Be(4);
        var options = questions.GetProperty("items").GetProperty("properties").GetProperty("options");
        options.GetProperty("minItems").GetInt32().Should().Be(2);
        options.GetProperty("maxItems").GetInt32().Should().Be(6);
        tool.ParametersSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("questions");
        tool.Description.Should().Contain("ends the turn").And.Contain("(Recommended)").And.Contain("no \"Other\" option")
            .And.Contain("confirmation flow").And.Contain("next message");
    }
}
