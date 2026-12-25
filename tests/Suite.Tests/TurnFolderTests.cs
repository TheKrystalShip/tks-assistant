using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.Turns;

using static TheKrystalShip.Assistant.Suite.Tests.Recorded;

namespace TheKrystalShip.Assistant.Suite.Tests;

public sealed class TurnFolderTests
{
    [Fact]
    public void A_turn_folds_into_its_calls_its_reply_and_its_usage()
    {
        var turn = Turn(4,
            Frame("turn.admitted", """{"type":"turn.admitted","seq":1,"turnId":"t_1","conversationId":"suite-x","ahead":0}"""),
            Started("c1", "server_status", """{"server":"Ketchup"}"""),
            Frame("tool.success", """{"type":"tool.success","seq":3,"callId":"c1","tool":"server_status","text":"running","card":{"kind":"server-status","id":7},"durationMs":4,"allowedHere":false}"""),
            Started("c2", "start_server", """{"server":"Ketchup"}"""),
            Failed("c2", "start_server", "Failed: nothing was done."),
            Frame("text.delta", """{"type":"text.delta","seq":6,"text":"Ketchup is "}"""),
            Frame("text.delta", """{"type":"text.delta","seq":7,"text":"running."}"""),
            Frame("turn.final", """{"type":"turn.final","seq":8,"text":"Ketchup is running.","usage":{"promptTokens":900,"cachedTokens":800,"responseTokens":12,"usedTokens":912,"contextWindow":32768,"remainingTokens":31856},"recordId":3,"outcome":"ok"}"""));

        turn.Error.Should().BeNull();
        turn.Reply.Should().Be("Ketchup is running.");
        turn.PromptTokens.Should().Be(900);
        turn.CachedTokens.Should().Be(800);
        turn.ResponseTokens.Should().Be(12);
        turn.Frames.Should().HaveCount(8);
        turn.Calls.Select(c => (c.Tool, c.Arguments, c.Result, c.Failed, c.Card, c.Order)).Should().Equal(
            ("server_status", """{"server":"Ketchup"}""", "running", false, "server-status", 4),
            ("start_server", """{"server":"Ketchup"}""", "Failed: nothing was done.", true, null, 5));
    }

    [Fact]
    public void What_stood_beside_the_message_and_what_the_answer_shows_of_the_past_are_kept_apart()
    {
        const string leak = """{"conversationId":"c1","recordId":7,"title":"Leak","at":"2026-10-14T14:00:00Z","said":"Marek is coming"}""";
        const string gone = """{"conversationId":"c2","recordId":9,"title":"Hall","at":"2026-10-15T14:00:00Z"}""";
        var turn = Turn(
            Frame("past.found", $$"""{"type":"past.found","seq":2,"turns":[{{leak}},{{gone}}]}"""),
            Frame("turn.final", $$"""{"type":"turn.final","seq":3,"text":"Marek.","recordId":12,"outcome":"ok","past":[{{leak}}]}"""));

        turn.Beside.Should().Equal("Leak: \"Marek is coming\"", "Hall");
        turn.Past.Should().Equal("Leak: \"Marek is coming\"");
        Turn(Final("Hello.")).Past.Should().BeEmpty();
        SuiteReport.Excerpt(new CaseOutcome { Turns = [turn] }).Should().Contain("  beside it: Hall").And.Contain("  shows: Leak: \"Marek is coming\"");
    }

    [Fact]
    public void A_reply_taken_back_is_not_the_reply_and_a_turn_that_fails_keeps_what_it_wrote()
    {
        var turn = Turn(
            Frame("text.delta", """{"type":"text.delta","seq":1,"text":"I'll check."}"""),
            Frame("text.reset", """{"type":"text.reset","seq":2}"""),
            Frame("text.delta", """{"type":"text.delta","seq":3,"text":"It is down."}"""),
            Frame("turn.error", """{"type":"turn.error","seq":4,"code":"assistant_failed","message":"the model failed"}"""));

        turn.Reply.Should().Be("It is down.");
        turn.Error.Should().Be("assistant_failed: the model failed");
    }

    [Fact]
    public void A_question_ends_the_turn_and_what_the_person_is_shown_holds_its_options()
    {
        var turn = Turn(
            Frame("question", """{"type":"question","seq":1,"callId":"c1","questions":[{"question":"Which server?","header":"Server","multiple":false,"custom":true,"options":[{"label":"Ketchup","description":"survival"},{"label":"Mustard"}]}]}"""),
            Final(""));

        turn.Questions.Should().ContainSingle().Which.Should().BeEquivalentTo(new QuestionRecord("Which server?", "Server", ["Ketchup", "Mustard"]));
        turn.Said.Should().Be("Which server?\nKetchup\nMustard");
    }

    [Fact]
    public void A_permission_ask_is_handed_back_to_be_answered()
    {
        var folder = new TurnFolder(new TurnResult(), 0);

        var asked = folder.Fold(Asked("server_action", "Stop Valheim"));

        asked.Should().Be(new AskedRequest("per_1", "server_action", "Stop Valheim"));
        folder.Fold(Started("c1", "server_status")).Should().BeNull();
    }

    [Fact]
    public void A_message_the_inbox_held_ends_the_turn_as_an_error()
    {
        var folder = new TurnFolder(new TurnResult(), 0);

        folder.Fold(Frame("input.held", """{"type":"input.held","seq":1,"inputId":"i1","delivery":"queue","conversationId":"c","turnId":"t"}"""));

        folder.Ended.Should().BeTrue();
    }

    [Fact]
    public void A_card_that_names_no_kind_or_is_no_object_has_none()
    {
        var turn = Turn(
            Started("c1", "a"),
            Frame("tool.success", """{"type":"tool.success","seq":2,"callId":"c1","tool":"a","text":"x","card":[1,2],"durationMs":1}"""),
            Started("c2", "b"),
            Frame("tool.success", """{"type":"tool.success","seq":4,"callId":"c2","tool":"b","text":"y","card":{"rows":[]},"durationMs":1}"""));

        turn.Calls.Select(c => c.Card).Should().Equal(null, null);
    }
}
