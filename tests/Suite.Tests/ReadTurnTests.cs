using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.Turns;

using static TheKrystalShip.Assistant.Suite.Tests.Recorded;

namespace TheKrystalShip.Assistant.Suite.Tests;

/// <summary>What the runner takes of a turn from what the harness tells of it.</summary>
public sealed class ReadTurnTests
{
    [Fact]
    public void A_turn_is_read_as_its_calls_its_reply_and_its_usage()
    {
        var turn = Turn(4,
            Started("c1", "server_status", """{"server":"Ketchup"}"""),
            Success("c1", "server_status", "running", """{"kind":"server-status","id":7}"""),
            Started("c2", "start_server", """{"server":"Ketchup"}""", "write"),
            Failed("c2", "start_server", "Failed: nothing was done."),
            Words("Ketchup is "), Words("running."),
            State("""{"recordId":3,"outcome":"ok","usage":{"promptTokens":900,"cachedTokens":800,"responseTokens":12,"usedTokens":912,"contextWindow":32768,"remainingTokens":31856}}""", "idle", ",\"stopReason\":\"end_turn\""));

        (turn.Error, turn.Reply).Should().Be((null, "Ketchup is running."));
        (turn.PromptTokens, turn.CachedTokens, turn.ResponseTokens).Should().Be((900, 800, 12));
        turn.Messages.Should().HaveCount(7);
        turn.Calls.Select(c => (c.Tool, c.Class, c.Arguments, c.Result, c.Failed, c.Card, c.Order)).Should().Equal(
            ("server_status", "read", """{"server":"Ketchup"}""", "running", false, "server-status", 4),
            ("start_server", "write", """{"server":"Ketchup"}""", "Failed: nothing was done.", true, null, 5));
    }

    [Fact]
    public void What_stood_beside_the_message_and_what_the_answer_shows_of_the_past_are_kept_apart()
    {
        const string leak = """{"conversationId":"c1","recordId":7,"title":"Leak","at":"2026-10-14T14:00:00Z","said":"Marek is coming"}""";
        const string gone = """{"conversationId":"c2","recordId":9,"title":"Hall","at":"2026-10-15T14:00:00Z"}""";
        var turn = Turn(State($$"""{"pastFound":[{{leak}},{{gone}}]}"""), Final("Marek.", $$""","past":[{{leak}}]"""));

        turn.Beside.Should().Equal("Leak: \"Marek is coming\"", "Hall");
        turn.Past.Should().Equal("Leak: \"Marek is coming\"");
        Turn(Final("Hello.")).Past.Should().BeEmpty();
        SuiteReport.Excerpt(new CaseOutcome { Turns = [turn] }).Should().Contain("  beside it: Hall").And.Contain("  shows: Leak: \"Marek is coming\"");
    }

    [Fact]
    public void A_reply_taken_back_is_not_the_reply_and_a_turn_that_fails_keeps_what_it_wrote()
    {
        var turn = Turn(Words("I'll check."), TakenBack(), Words("It is down."), Error("assistant_failed", "the model failed"));

        (turn.Reply, turn.Error).Should().Be(("It is down.", "assistant_failed: the model failed"));
    }

    [Fact]
    public void A_question_ends_the_turn_and_what_the_person_is_shown_holds_its_options()
    {
        var turn = Turn(
            Question("c1", """[{"question":"Which server?","header":"Server","multiple":false,"custom":true,"options":[{"label":"Ketchup","description":"survival"},{"label":"Mustard"}]}]"""),
            Final(""));

        turn.Questions.Should().ContainSingle().Which.Should().BeEquivalentTo(new QuestionRecord("Which server?", "Server", ["Ketchup", "Mustard"]));
        turn.Said.Should().Be("Which server?\nKetchup\nMustard");
    }

    [Fact]
    public void A_card_that_names_no_kind_or_is_no_object_has_none()
    {
        var turn = Turn(Started("c1", "a"), Success("c1", "a", "x", "[1,2]"), Started("c2", "b"), Success("c2", "b", "y", """{"rows":[]}"""));

        turn.Calls.Select(c => c.Card).Should().Equal(null, null);
    }

    [Fact]
    public void A_call_whose_id_the_model_used_again_is_another_call()
    {
        var turn = Turn([.. Call("c1", "a", result: "one"), .. Call("c1", "a", result: "two"), Final("Both.")]);

        turn.Calls.Select(c => c.Result).Should().Equal("one", "two");
    }
}
