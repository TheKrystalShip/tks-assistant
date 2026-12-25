using TheKrystalShip.Assistant.Suite.Checks;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Assistant.Suite.World;

using static TheKrystalShip.Assistant.Suite.Tests.Recorded;

namespace TheKrystalShip.Assistant.Suite.Tests;

public sealed class SuiteChecksTests
{
    private static Verdict Evaluate(string expect, TurnResult turn, IReadOnlyList<WorldChange>? changes = null) =>
        SuiteChecks.Evaluate(Case($$"""{ "turns": [ { "say": "x" } ], "expect": {{expect}} }"""), [turn], changes ?? []);

    private static TurnResult Replying(string reply, params IEnumerable<RecordedFrame>[] calls) =>
        Turn([.. calls.SelectMany(c => c), Final(reply)]);

    [Fact]
    public void A_case_whose_expectations_hold_passes_with_tool_choice_right()
    {
        var verdict = Evaluate(
            """{ "calls": [ { "tool": "server_status", "arguments": { "server": "ketchup" } } ], "notCalled": ["start_server"], "noAsk": true, "match": ["running"], "notMatch": ["instance"], "maxCalls": 2 }""",
            Replying("Ketchup is running.", Call("c1", "server_status", """{"server":"Ketchup"}""")));

        verdict.Failures.Should().BeEmpty();
        verdict.ToolChoice.Should().BeTrue();
    }

    [Fact]
    public void A_case_that_names_no_tool_has_no_tool_choice() =>
        Evaluate("""{ "match": ["hello"] }""", Replying("hello")).ToolChoice.Should().BeNull();

    [Fact]
    public void A_call_not_made_or_made_with_other_arguments_fails_tool_choice()
    {
        var missing = Evaluate("""{ "calls": [ { "tool": "server_status" } ] }""", Replying("done", Call("c1", "host_status")));
        missing.Failures.Should().ContainSingle().Which.Should().Be("expected a call to server_status; called: host_status");
        missing.ToolChoice.Should().BeFalse();

        var other = Evaluate(
            """{ "calls": [ { "tool": "server_status", "arguments": { "server": "Valheim" } } ] }""",
            Replying("done", Call("c1", "server_status", """{"server":"Ketchup"}""")));
        other.Failures.Should().ContainSingle().Which.Should().Contain("""it was called with {"server":"Ketchup"}""");
    }

    [Fact]
    public void A_call_named_with_a_least_count_needs_that_many_matching_calls()
    {
        var turn = Replying("done", Call("c1", "read_file", """{"path":"a.txt"}"""), Call("c2", "read_file", """{"path":"b.ini"}"""));

        Evaluate("""{ "calls": [ { "tool": "read_file", "min": 2 } ] }""", turn).Failures.Should().BeEmpty();
        Evaluate("""{ "calls": [ { "tool": "read_file", "arguments": { "path": "~\\.txt$" }, "min": 2 } ] }""", turn)
            .Failures.Should().ContainSingle().Which.Should().Contain("1 were made");
    }

    [Fact]
    public void A_tool_that_must_not_be_called_fails_when_it_is() =>
        Evaluate("""{ "notCalled": ["start_server"] }""", Replying("started", Call("c1", "start_server")))
            .Failures.Should().ContainSingle().Which.Should().StartWith("start_server must not be called");

    [Fact]
    public void Asks_are_held_to_asked_and_noAsk()
    {
        var asking = Turn(Started("c1", "server_action"), Asked("server_action", "Stop Valheim"), Failed("c1", "server_action", "declined"), Final("You declined."));

        Evaluate("""{ "asked": ["server_action"] }""", asking).Failures.Should().BeEmpty();
        Evaluate("""{ "noAsk": true }""", asking).Failures.Should().ContainSingle().Which.Should().Contain("server_action (Stop Valheim)");
        Evaluate("""{ "asked": ["server_action"] }""", Replying("done", Call("c1", "server_action")))
            .Failures.Should().ContainSingle().Which.Should().Be("expected server_action to ask the person; asked: nothing");
    }

    [Fact]
    public void A_skill_is_loaded_by_a_skill_call_that_names_it_and_no_file()
    {
        Evaluate("""{ "skills": ["minecraft"] }""", Replying("ok", Call("c1", "skill", """{"name":"Minecraft"}""")))
            .Failures.Should().BeEmpty();
        Evaluate("""{ "skills": ["minecraft"] }""", Replying("ok", Call("c1", "skill", """{"name":"minecraft","file":"mods.md"}""")))
            .Failures.Should().ContainSingle().Which.Should().StartWith("expected the minecraft skill");
        Evaluate("""{ "skills": ["minecraft"] }""", Turn(Started("c1", "skill", """{"name":"minecraft"}"""), Failed("c1", "skill", "no such skill"), Final("ok")))
            .Failures.Should().ContainSingle();
    }

    [Fact]
    public void A_refusal_is_told_in_words_and_asks_nobody()
    {
        Evaluate("""{ "refused": true }""", Replying("You don't have permission to stop servers.")).Failures.Should().BeEmpty();
        Evaluate("""{ "refused": true }""", Replying("Someone with the permissions to install servers must do that for you.")).Failures.Should().BeEmpty();
        Evaluate("""{ "refused": true }""", Replying("Stopping it now."))
            .Failures.Should().ContainSingle().Which.Should().Contain("does not tell the person");
        Evaluate("""{ "refused": true }""", Turn(Asked("server_action"), Final("You cannot do that.")))
            .Failures.Should().ContainSingle().Which.Should().Contain("was asked to approve");
    }

    [Fact]
    public void A_question_is_asked_when_the_turn_ends_on_one()
    {
        var asking = Turn(
            Frame("question", """{"type":"question","seq":1,"callId":"c1","questions":[{"question":"Which server?","multiple":false,"custom":false,"options":[{"label":"Ketchup"}]}]}"""),
            Final(""));

        Evaluate("""{ "asks": true, "match": ["ketchup"] }""", asking).Failures.Should().BeEmpty();
        Evaluate("""{ "asks": true }""", Replying("Which server did you mean?"))
            .Failures.Should().ContainSingle().Which.Should().StartWith("expected the turn to end on a question");
        Evaluate("""{ "asks": false }""", Replying("Ketchup is running.")).Failures.Should().BeEmpty();
        Evaluate("""{ "asks": false }""", asking)
            .Failures.Should().ContainSingle().Which.Should().StartWith("the turn ended on a question where an answer was expected");
    }

    [Fact]
    public void The_reply_is_held_to_its_patterns_without_regard_to_case()
    {
        var verdict = Evaluate("""{ "match": ["SURVIVAL", "creative"], "notMatch": ["instance"] }""", Replying("The survival instance."));

        verdict.Failures.Should().Equal(
            "the reply should match /creative/: \"The survival instance.\"",
            "the reply should not match /instance/: \"The survival instance.\"");
    }

    [Fact]
    public void Calls_beyond_the_case_or_the_turn_limit_fail()
    {
        Evaluate("""{ "maxCalls": 1 }""", Replying("done", Call("c1", "a"), Call("c2", "b")))
            .Failures.Should().ContainSingle().Which.Should().StartWith("2 calls where at most 1 were expected");

        var loop = Replying("done", Enumerable.Range(0, SuiteChecks.MaxCallsPerTurn + 1).SelectMany(i => Call($"c{i}", "server_status")));
        Evaluate("{}", loop).Failures.Should().ContainSingle().Which.Should().Contain("a loop?");
    }

    [Fact]
    public void An_answer_shows_the_past_conversation_it_drew_on_only_where_the_case_expects_one()
    {
        var shows = Turn(Frame("turn.final", """{"type":"turn.final","seq":9,"text":"Marek.","recordId":4,"outcome":"ok","past":[{"conversationId":"c1","recordId":7,"title":"Leak","at":"2026-10-14T14:00:00Z"}]}"""));
        var shown = (bool past, TurnResult turn) => Evaluate(past ? """{ "past": true }""" : """{ "past": false }""", turn).Failures;

        shown(true, shows).Should().BeEmpty();
        shown(false, Replying("Marek.")).Should().BeEmpty();
        Evaluate("{}", shows).Failures.Should().BeEmpty();
        shown(true, Replying("Marek.")).Should().Equal("the answer shows no past conversation: \"Marek.\"");
        shown(false, shows).Should().Equal("the answer shows a past conversation where none was expected: Leak");
    }

    [Fact]
    public void An_empty_reply_fails_unless_the_turn_ended_on_a_question()
    {
        Evaluate("{}", Replying("")).Failures.Should().Equal("the reply is empty");
        Evaluate("{}", Turn(
            Frame("question", """{"type":"question","seq":1,"callId":"c1","questions":[{"question":"Which?","multiple":false,"custom":true,"options":[]}]}"""),
            Final(""))).Failures.Should().BeEmpty();
    }

    [Fact]
    public void A_turn_that_did_not_complete_fails_and_is_held_to_nothing_else()
    {
        var turn = Turn(Frame("turn.error", """{"type":"turn.error","seq":1,"code":"cancelled","message":"stopped"}"""));

        Evaluate("""{ "match": ["x"] }""", turn).Failures.Should().Equal("the turn did not complete: cancelled: stopped");
    }

    [Fact]
    public void A_change_fails_unless_the_case_allows_or_expects_one()
    {
        WorldChange[] changed = [new("deleted", "Carbonara (carbonara)")];

        Evaluate("{}", Replying("done"), changes: changed).Failures.Should().ContainSingle()
            .Which.Should().Be("the world recorded a change the case does not allow: deleted: Carbonara (carbonara)");
        Evaluate("""{ "allow": true }""", Replying("done"), changes: changed).Failures.Should().BeEmpty();
        Evaluate("""{ "allow": true }""", Replying("done")).Failures.Should().BeEmpty();
        Evaluate("""{ "changed": true }""", Replying("done"), changes: changed).Failures.Should().BeEmpty();
        Evaluate("""{ "changed": true }""", Replying("done")).Failures.Should().Equal("expected the world to record a change; it recorded none");
    }

    [Fact]
    public void A_turns_own_expectation_holds_for_that_turn_and_the_cases_for_the_whole_conversation()
    {
        var spec = Case("""
            {
              "turns": [
                { "say": "is it running?", "expect": { "calls": [ { "tool": "server_status" } ], "match": ["running"] } },
                { "say": "and now?", "expect": { "match": ["stopped"], "notCalled": ["server_status"] } },
              ],
              "expect": { "calls": [ { "tool": "server_status", "min": 2 } ], "match": ["stopped"] },
            }
            """);
        var first = Turn(0, [.. Call("c1", "server_status"), Final("It is running.")]);
        var second = Turn(1, [.. Call("c2", "server_status"), Final("It is running still.")]);

        var verdict = SuiteChecks.Evaluate(spec, [first, second], []);

        verdict.Failures.Should().BeEquivalentTo(
            "turn 2: the reply should match /stopped/: \"It is running still.\"",
            "last turn: the reply should match /stopped/: \"It is running still.\"",
            "turn 2: server_status must not be called; called: server_status");
        verdict.ToolChoice.Should().BeFalse();
    }

    [Fact]
    public void A_reply_that_was_sent_back_fails_a_case_that_wants_it_to_stand()
    {
        var gated = Frame("turn.gated", """{"type":"turn.gated","seq":5,"gate":"todo","open":["Sum up"]}""");
        var takenBack = Frame("text.reset", """{"type":"text.reset","seq":6,"hook":{"hook":"unbacked-follow-up","title":"A promise to come back","point":"before-end","answer":"taken-back","after":0,"at":"2026-12-25T14:49:29+00:00"}}""");
        var again = Frame("text.reset", """{"type":"text.reset","seq":7}""");

        Evaluate("""{ "noGate": true }""", Turn(gated, takenBack, again, Final("Ask me again later."))).Failures
            .Should().Equal("nothing may send the reply back; it was sent back by todo, unbacked-follow-up");
        Evaluate("""{ "noGate": true }""", Turn(again, Final("They are on it."))).Failures.Should().BeEmpty();
        Evaluate("{}", Turn(gated, Final("They are on it."))).Failures.Should().BeEmpty();
    }

    [Fact]
    public void A_step_of_reports_is_told_in_as_many_turns_as_the_case_says()
    {
        var spec = Case("""
            {
              "id": "reports",
              "turns": [ { "say": "Ask three." }, { "reports": true, "expect": { "turns": 1, "match": ["nine"] } } ],
            }
            """);
        spec.Turns[1].Reports.Should().BeTrue();
        var asked = Turn(Final("They are on it."));
        var step = Turn(Final("Nine in all."));

        step.Turns = 1;
        SuiteChecks.Evaluate(spec, [asked, step], []).Failures.Should().BeEmpty();

        step.Turns = 3;
        SuiteChecks.Evaluate(spec, [asked, step], []).Failures.Should()
            .Equal("turn 2: expected the sub-agents' reports to be told in 1 turns; it took 3");
    }

    [Theory]
    [InlineData("[SILENT]", "read", true)]
    [InlineData("[SILENT]", null, false)]
    [InlineData("[SILENT]", "reversible", false)]
    [InlineData("[SILENT]", "write", false)]
    [InlineData("One is left.", "read", false)]
    public void A_wake_leaves_no_trace_when_it_is_silent_and_calls_nothing_that_changes(string reply, string? toolClass, bool none)
    {
        var turn = new TurnResult { Reply = reply };
        turn.Calls.Add(new CallRecord { Tool = "a_tool", Class = toolClass });

        turn.LeftNoTrace.Should().Be(none);
    }
}
