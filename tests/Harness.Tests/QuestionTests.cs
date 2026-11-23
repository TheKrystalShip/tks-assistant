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
                $$"""{"questions":[{"question":"Which?","header":"{{new string('h', 31)}}","options":[{"label":"A"},{"label":"a"}]},{"question":"Q","options":[{"label":" "},{"label":"B"}]},{"question":" ","options":[{"label":"C"},{"label":"D"}]}]}""")),
            Steps.Say("Ok."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var text = frames.Single(f => f.Type == "tool.failed").Str("text")!;
        text.Should().Contain("question 3 has no question text")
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
        options.TryGetProperty("minItems", out _).Should().BeFalse("a question may have no options");
        options.GetProperty("maxItems").GetInt32().Should().Be(6);
        questions.GetProperty("items").TryGetProperty("required", out _).Should().BeFalse("a question or a header is enough, which the tool checks");
        tool.ParametersSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("questions");
        tool.Description.Should().Contain("ends the turn").And.Contain("(Recommended)").And.Contain("no \"Other\" option")
            .And.Contain("confirmation flow").And.Contain("next message");
    }

    // ---- what a small model writes --------------------------------------------------------------

    [Fact]
    public async Task A_question_written_as_its_header_alone_is_asked_as_that_header()
    {
        // The call Gemma 4 E2B made on the phone: every question's text in header, none in question.
        await using var run = await AskAsync(
            """{"questions":[{"header":"Art Style Preference","options":[{"label":"Digital Painting"},{"label":"Concept Art"},{"label":"Other (Please specify)"}]}]}""");

        var asked = run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0];
        asked.GetProperty("question").GetString().Should().Be("Art Style Preference");
        asked.TryGetProperty("header", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_question_with_no_options_is_answered_in_the_persons_own_words()
    {
        await using var run = await AskAsync("""{"questions":[{"question":"What does Damson like?","custom":false}]}""");

        var asked = run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0];
        asked.GetProperty("options").GetArrayLength().Should().Be(0);
        asked.GetProperty("custom").GetBoolean().Should().BeTrue("with nothing to pick, the person writes");
        asked.GetProperty("multiple").GetBoolean().Should().BeFalse();
        run.Frames.Single(f => f.Type == "tool.success").Str("text").Should().Contain("(in their own words)");
    }

    [Fact]
    public async Task Options_written_as_plain_labels_are_read_as_options()
    {
        await using var run = await AskAsync("""{"questions":[{"question":"Tea or coffee?","options":["Tea","Coffee"]}]}""");

        var options = run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0].GetProperty("options");
        options.EnumerateArray().Select(o => o.GetProperty("label").GetString()).Should().Equal("Tea", "Coffee");
    }

    [Theory]
    [InlineData("Other (Please specify)")]
    [InlineData("Something else")]
    [InlineData("None of these, I'll type it")]
    [InlineData("A gift card, please specify which")]
    public async Task A_choice_standing_for_the_persons_own_words_is_dropped_when_they_may_write_anyway(string other)
    {
        await using var run = await AskAsync(
            $$"""{"questions":[{"question":"Which?","options":[{"label":"Plants"},{"label":"Paints"},{"label":"{{other}}"}]}]}""");

        var options = run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0].GetProperty("options");
        options.EnumerateArray().Select(o => o.GetProperty("label").GetString()).Should().Equal("Plants", "Paints");
    }

    [Fact]
    public async Task An_other_choice_stays_when_written_answers_are_off_or_dropping_it_would_leave_one()
    {
        await using var off = await AskAsync("""{"questions":[{"question":"Which?","custom":false,"options":[{"label":"Plants"},{"label":"Other"}]}]}""");
        await using var one = await AskAsync("""{"questions":[{"question":"Which?","options":[{"label":"Plants"},{"label":"Other"}]}]}""");

        foreach (var run in new[] { off, one })
            run.Frames.Single(f => f.Type == "question").Data.GetProperty("questions")[0].GetProperty("options")
                .EnumerateArray().Select(o => o.GetProperty("label").GetString()).Should().Equal("Plants", "Other");
    }
}
