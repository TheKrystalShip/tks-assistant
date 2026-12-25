using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Hermes Agent's tool-call loop guard as the loop applies it: guidance on results, references for repeats,
/// and, with hard stops on, refused calls and an ended turn. With it, the budget notice and the continuation
/// of a step cut off at its token limit.
/// </summary>
public class LoopGuardTests
{
    private static readonly string Schema =
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""";

    private static readonly LlmToolDefinition Lookup =
        LlmToolDefinition.FromSchema(new Tool("lookup"), "Looks something up.", Schema) with { Kind = "read" };

    private static readonly LlmToolDefinition Other =
        LlmToolDefinition.FromSchema(new Tool("other"), "Reads something else.", Schema) with { Kind = "read" };

    private static readonly LlmToolDefinition Change =
        LlmToolDefinition.FromSchema(new Tool("change"), "Changes something.", Schema) with { Kind = "write" };

    private static readonly LlmToolDefinition Poll =
        LlmToolDefinition.FromSchema(new Tool("poll"), "Watches something.", Schema) with { Kind = "read", Repeatable = true };

    private static readonly LlmToolDefinition Check =
        LlmToolDefinition.FromSchema(new Tool("check"), "Checks something.", Schema) with { Kind = "read", FailureTolerant = true };

    private readonly IToolDispatcher _tools = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    /// <summary>Answers each request with the next scripted round and keeps every request it was sent.</summary>
    private sealed class Script(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<List<LlmMessage>> Sent { get; } = [];

        public List<string?> ToolChoices { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            ToolChoices.Add(options?.ToolChoice);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : Text("(nothing scripted)"))
                yield return chunk;
        }

        /// <summary>The content of the newest tool message of each request after the first.</summary>
        public List<string> Results => Sent.Skip(1).Select(m => m.LastOrDefault(x => x.Role == LlmRole.Tool)?.Content ?? "").ToList();
    }

    private static LlmStreamChunk[] Call(string tool, string name) =>
    [
        new(null, [new LlmToolCall(new Tool(tool), ToolArguments.Parse($$"""{"name":"{{name}}"}"""))], false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Text(string text, string? finish = null) =>
        [new(text, null, false), new(null, null, true, FinishReason: finish)];

    private LlmAgent Agent(Script script) =>
        TestContext.RoomyAgent(TestScheduler.Over(script), _tools, _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn(bool hardStop = false, params LlmToolDefinition[] tools) => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "look it up",
        SystemPrompt = "system",
        Tools = tools.Length == 0 ? [Lookup, Other, Change, Poll, Check] : tools,
        HardStop = hardStop,
    };

    private static AgentTurn TurnWhen(Func<bool> hardStopWhen) => Turn() with { HardStopWhen = hardStopWhen };

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    private void Answers(string tool, ToolOutput output) =>
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == tool), Arg.Any<CancellationToken>()).Returns(output);

    [Fact]
    public async Task ACallFailingTwiceWithTheSameArguments_CarriesAWarningNote_AndTheTurnGoesOn()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var script = new Script(Call("lookup", "a"), Call("lookup", "a"), Text("It kept breaking."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[0].Should().NotContain("[note:");
        script.Results[1].Should().Contain("[note: lookup has failed 2 times with identical arguments.")
            .And.NotContain("repeated_exact_failure_warning", "the decision's code is for the log");
        events[^1].Text.Should().Be("It kept breaking.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
        events[^1].Limit.Should().BeNull();
    }

    [Fact]
    public async Task OneToolFailingTwice_WithDifferentArguments_CarriesTheRecoveryHint()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var script = new Script(Call("lookup", "a"), Call("lookup", "b"), Text("No."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[0].Should().NotContain("[note:");
        script.Results[1].Should().Contain("[note: lookup has failed 2 times this turn. Read the last error")
            .And.Contain("answer the person with what you already have").And.Contain("Do not report a result it did not give.");
    }

    [Fact]
    public async Task AToolThatMakesChanges_FailingTwice_SaysNothingWasMade_AndThatTheReplyMustNotSayItWas()
    {
        Answers("change", ToolOutput.Failure("bad name"));
        var script = new Script(Call("change", "a"), Call("change", "b"), Text("It failed."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[1].Should().Contain("[note: change has failed 2 times this turn, and nothing has been made.")
            .And.Contain("Do not say it was made.");
    }

    [Fact]
    public async Task ACallThePersonSaidNoTo_IsTheirAnswer_AndNeverCountsAsAFailure()
    {
        var rejected = new ToolPermission("r1", "change", [], "Change", null, null, ToolPermission.Rejected);
        Answers("change", ToolOutput.Failure("The person said no.") with { Permission = rejected });
        var script = new Script(Call("change", "a"), Call("change", "b"), Call("change", "c"), Text("Declined."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results.Should().AllSatisfy(r => r.Should().NotContain("[note:"));
    }

    [Fact]
    public async Task ARefusalOnARule_IsNoFailureOfTheTool()
    {
        Answers("change", ToolOutput.Failure("Refused: the person may not do that.") with { Refused = true });
        var script = new Script(Call("change", "a"), Call("change", "b"), Call("change", "c"), Text("Not allowed."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results.Should().AllSatisfy(r => r.Should().NotContain("[note:"));
    }

    [Fact]
    public async Task WithoutHardStops_NothingEndsTheTurn_HoweverOftenAToolFails()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var rounds = Enumerable.Range(0, 12).Select(i => Call("lookup", $"n{i}")).Append(Text("Gave up.")).ToArray();
        var script = new Script(rounds);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        events[^1].Text.Should().Be("Gave up.");
        await _tools.Received(12).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithHardStops_OneToolFailingEightTimes_EndsTheTurnWithHermessReply()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var rounds = Enumerable.Range(0, 12).Select(i => Call("lookup", $"n{i}")).ToArray();
        var script = new Script(rounds);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        await _tools.Received(8).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        script.Sent.Should().HaveCount(8, "no request follows the round that ended the turn");
        events[^1].Text.Should().Be(
            "I stopped retrying because I kept running lookup 8 times without making progress. The last result above "
            + "shows what blocked it. Tell me how you'd like to proceed, or send `continue` and I'll try a different approach.");
        var reply = events[^1].Text;
        events[^2].Should().Match<AgentEvent>(e => e.Kind == AgentEventKind.Token && e.Text == reply);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
        events[^1].Limit.Should().Be(TurnLimits.LoopGuard);
    }

    [Fact]
    public async Task HardStopsTheHostTurnsOnMidTurn_EndTheTurnFromThatDecisionOn()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var rounds = Enumerable.Range(0, 12).Select(i => Call("lookup", $"n{i}")).Append(Text("Gave up.")).ToArray();
        var script = new Script(rounds);
        var followed = true;
        var calls = 0;
        _tools.When(t => t.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()))
            .Do(_ => followed = ++calls < 3);

        var events = await DrainAsync(Agent(script).RunStreamAsync(TurnWhen(() => !followed)));

        await _tools.Received(8).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
        events[^1].Text.Should().StartWith("I stopped retrying");
    }

    [Fact]
    public async Task HardStopsTheHostLeavesOff_EndNothing()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var rounds = Enumerable.Range(0, 12).Select(i => Call("lookup", $"n{i}")).Append(Text("Gave up.")).ToArray();
        var script = new Script(rounds);

        var events = await DrainAsync(Agent(script).RunStreamAsync(TurnWhen(() => false)));

        events[^1].Text.Should().Be("Gave up.");
    }

    [Fact]
    public async Task AFailureTolerantTool_IsNeverHaltedForFailingWithDifferentArguments()
    {
        Answers("check", ToolOutput.Failure("3 problems found"));
        var rounds = Enumerable.Range(0, 10).Select(i => Call("check", $"n{i}")).Append(Text("Found problems.")).ToArray();
        var script = new Script(rounds);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        events[^1].Text.Should().Be("Found problems.");
        await _tools.Received(10).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithHardStops_FiveIdenticalFailuresInARow_EndTheTurnAsAStreak()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var script = new Script(Enumerable.Range(0, 7).Select(_ => Call("lookup", "a")).ToArray());

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        await _tools.Received(5).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        events[^1].Text.Should().StartWith("I stopped retrying because I kept running lookup 5 times");
    }

    [Fact]
    public async Task WithHardStops_ACallThatFailedFiveTimes_IsRefusedTheSixth_AndEndsTheTurn()
    {
        // Other calls between the failures keep them from being a streak or a cycle.
        Answers("lookup", ToolOutput.Failure("it broke"));
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == "other"), Arg.Any<CancellationToken>())
            .Returns(call => new ToolOutput("found " + call.Arg<LlmToolCall>().GetString("name")));
        var rounds = Enumerable.Range(0, 6).SelectMany(i => new[] { Call("lookup", "a"), Call("other", $"n{i}") }).ToArray();
        var script = new Script(rounds);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        await _tools.Received(5).ExecuteAsync(
            Arg.Is<LlmToolCall>(c => c.Name.Name == "lookup"), Arg.Any<CancellationToken>());
        _store.Turns.Single().Tools[^1].Summary.Should().StartWith(
            "Blocked lookup: the same tool call failed 5 times with identical arguments.");
        events[^1].Text.Should().StartWith("I stopped retrying because I kept running lookup 5 times");
    }

    [Fact]
    public async Task ACallWhoseAnswerChanged_IsReadAsItIs()
    {
        var answers = new Queue<string>(["copying 10%", "copying 40%", "copying 90%"]);
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == "lookup"), Arg.Any<CancellationToken>())
            .Returns(_ => new ToolOutput(answers.Dequeue()));
        var script = new Script(Call("lookup", "a"), Call("lookup", "a"), Call("lookup", "a"), Text("Nearly done."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results.Take(3).Should().Equal("copying 10%", "copying 40%", "copying 90%");
    }

    [Fact]
    public async Task AChangeThatLands_MakesTheNextRetryANewExperiment()
    {
        var results = new Queue<ToolOutput>(Enumerable.Repeat(ToolOutput.Failure("no"), 4)
            .Append(ToolOutput.Failure("no")));
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == "lookup"), Arg.Any<CancellationToken>())
            .Returns(_ => results.Dequeue());
        Answers("change", new ToolOutput("changed"));
        var script = new Script(
            Call("lookup", "a"), Call("lookup", "a"), Call("lookup", "a"), Call("lookup", "a"),
            Call("change", "a"), Call("lookup", "a"), Text("Still no."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        events[^1].Text.Should().Be("Still no.");
        script.Results[^1].Should().NotContain("repeated_exact_failure", "the change restarted the count");
    }

    [Fact]
    public async Task WithoutHardStops_ACallFailingFiveTimesWithTheSameArguments_IsNotRunASixth_AndTheModelAnswers()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var script = new Script([.. Enumerable.Range(0, 6).Select(_ => Call("lookup", "a")), Text("It kept breaking.")]);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        await _tools.Received(5).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        script.Results[5].Should().Contain("lookup was not run again: it failed 5 times with these same arguments.");
        script.ToolChoices.Last().Should().Be("none", "the model answers the person instead of calling again");
        events[^1].Text.Should().Be("It kept breaking.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
        events[^1].Limit.Should().Be(TurnLimits.LoopGuard, "the model answered because the guard closed the turn");
    }

    [Fact]
    public async Task ATurnTheGuardClosed_ThatWritesNothing_StillSaysTheGuardEndedIt()
    {
        Answers("lookup", ToolOutput.Failure("it broke"));
        var script = new Script([.. Enumerable.Range(0, 6).Select(_ => Call("lookup", "a")), Text(""), Text(""), Text("")]);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        (events[^1].Outcome, events[^1].Limit).Should().Be((TurnOutcome.Empty, TurnLimits.LoopGuard));
    }

    [Fact]
    public async Task TheSameCallRefusedOnARuleFiveTimes_IsNotRunASixth_AndTheModelAnswers()
    {
        Answers("change", ToolOutput.Failure("An amount report names its line.") with { Refused = true });
        var script = new Script([.. Enumerable.Range(0, 6).Select(_ => Call("change", "a")), Text("Which line is it?")]);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        await _tools.Received(5).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        script.Results[2].Should().Contain("this is the 3rd consecutive identical call to change");
        script.ToolChoices.Last().Should().Be("none", "the model answers the person instead of calling again");
        events[^1].Text.Should().Be("Which line is it?");
    }

    [Fact]
    public async Task TheThirdIdenticalCall_WithTheSameResult_CarriesTheNote()
    {
        Answers("lookup", new ToolOutput("ketchup is running"));
        var script = new Script(Call("lookup", "a"), Call("lookup", "a"), Call("lookup", "a"), Text("Running."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[1].Should().NotContain("consecutive identical call");
        script.Results[2].Should().Contain(
            "[note: this is the 3rd consecutive identical call to lookup with identical arguments returning the same "
            + "result. Do not repeat it — change arguments, use a different tool, or proceed with what you have.]");
        await _tools.Received(3).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APoller_RepeatingItsCall_DrawsNoNote()
    {
        Answers("poll", new ToolOutput("still copying"));
        var script = new Script(Call("poll", "a"), Call("poll", "a"), Call("poll", "a"), Call("poll", "a"), Text("Done."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results.Should().OnlyContain(r => !r.Contains("[note:"));
    }

    [Fact]
    public async Task WithHardStops_AStreakOfFiveIdenticalCalls_EndsTheTurn()
    {
        Answers("change", new ToolOutput("ok"));
        var script = new Script(Enumerable.Range(0, 7).Select(_ => Call("change", "a")).ToArray());

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn(hardStop: true)));

        await _tools.Received(5).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        events[^1].Text.Should().StartWith("I stopped retrying because I kept running change 5 times");
    }

    [Fact]
    public async Task ACycleOfTwoCalls_RepeatedThreeTimes_CarriesTheCycleNote()
    {
        Answers("lookup", new ToolOutput("a says x"));
        Answers("other", new ToolOutput("b says y"));
        var script = new Script(
            Call("lookup", "a"), Call("other", "b"), Call("lookup", "a"), Call("other", "b"),
            Call("lookup", "a"), Call("other", "b"), Text("Same as before."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[4].Should().NotContain("cycle");
        script.Results[5].Should().Contain(
            "[note: the last 3 rounds repeated the same cycle of 2 tool calls (ending with other) with identical "
            + "arguments and identical results.");
    }

    [Fact]
    public async Task ALongResultRepeatedUnchanged_IsReadAsAReferenceToTheFirst()
    {
        var page = new string('x', ToolLoopGuard.StubMinChars);
        Answers("lookup", new ToolOutput(page));
        var script = new Script(Call("lookup", "a"), Call("lookup", "a"), Text("Same."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Results[0].Should().Be(page);
        script.Results[1].Should().Be(
            "[note: this result is byte-identical to the lookup result earlier this turn (call_id tc_0). Refer to that "
            + "result; it has not changed. Args: {\"name\":\"a\"}]"
            + "\n\n[note: lookup returned the same result 2 times. "
            + "Use the result already provided or change the query instead of repeating it unchanged.]");
        _store.Turns.Single().Tools[1].Summary.Should().Be(page, "the record keeps the result whole");
    }

    [Fact]
    public async Task ACallTheSchemaRejects_CountsAsAFailure()
    {
        var script = new Script(
            [new(null, [new LlmToolCall(new Tool("lookup"), ToolArguments.Parse("{}"))], false), new(null, null, true)],
            [new(null, [new LlmToolCall(new Tool("lookup"), ToolArguments.Parse("{}"))], false), new(null, null, true)],
            Text("I could not make that request."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        await _tools.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        script.Results[1].Should().Contain("missing required property 'name'");
    }

    // ── the budget notice ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheBudgetNotice_IsGivenOnce_OnTheNewestResult_AtItsShareOfTheSteps()
    {
        Answers("lookup", new ToolOutput("found"));
        var script = new Script(Call("lookup", "a"), Call("lookup", "b"), Call("lookup", "c"), Text("Done."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn() with { Steps = 6, BudgetWarningRatio = 0.5 }));

        script.Results[0].Should().NotContain("SYSTEM NOTICE");
        script.Results[1].Should().NotContain("SYSTEM NOTICE");
        script.Results[2].Should().EndWith(
            "[SYSTEM NOTICE — iteration budget checkpoint] You have used 3 of 6 iterations. Checkpoint durable "
            + "progress now, then continue the task; do not stop solely because of this warning.");
        script.Sent.Skip(4).SelectMany(m => m).Count(m => m.Content.Contains("SYSTEM NOTICE")).Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task WithoutAStepLimit_ThereIsNoBudgetNotice()
    {
        Answers("lookup", new ToolOutput("found"));
        var script = new Script(Call("lookup", "a"), Call("lookup", "b"), Text("Done."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn() with { BudgetWarningRatio = 0.1 }));

        script.Results.Should().OnlyContain(r => !r.Contains("SYSTEM NOTICE"));
    }

    // ── the output limit ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AStepCutOffAtItsTokenLimit_IsContinued_AndTheReplyIsBothParts()
    {
        var script = new Script(Text("The first half, ", FinishReasons.Length), Text("and the second half."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.Sent[1][^2].Should().Match<LlmMessage>(m => m.Role == LlmRole.Assistant && m.Content == "The first half, ");
        script.Sent[1][^1].Should().Match<LlmMessage>(m => m.Role == LlmRole.User && m.Content == new LlmAgentOptions().OutputLimitNote);
        events[^1].Text.Should().Be("The first half, and the second half.");
        _store.Turns.Single().Final.Should().Be("The first half, and the second half.");
    }

    [Fact]
    public async Task AThirdStepCutOffInARow_FailsTheTurn()
    {
        var script = new Script(
            Text("one ", FinishReasons.Length), Text("two ", FinishReasons.Length), Text("three", FinishReasons.Length));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        events[^1].Kind.Should().Be(AgentEventKind.Error);
        events[^1].ErrorMessage.Should().Be("Response still truncated after 2 output token limit continuations");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Error);
    }

    [Fact]
    public async Task TheSameWordsOverAnotherPicture_AreAnotherResult_AndOverTheSamePictureARepeat()
    {
        byte shade = 0;
        ToolOutput Look(bool moves) => new("The screen.", Images: [new LlmImage("image/png", [moves ? ++shade : (byte)0])]);
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == "lookup"), Arg.Any<CancellationToken>()).Returns(_ => Look(moves: true));
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == "change"), Arg.Any<CancellationToken>()).Returns(_ => Look(moves: false));
        var moving = new Script(Call("lookup", "a"), Call("lookup", "a"), Call("lookup", "a"), Text("Done."));
        var still = new Script(Call("change", "a"), Call("change", "a"), Call("change", "a"), Text("Done."));

        await DrainAsync(Agent(moving).RunStreamAsync(Turn()));
        await DrainAsync(Agent(still).RunStreamAsync(Turn()));

        moving.Results.Should().AllSatisfy(r => r.Should().NotContain("[note:"));
        still.Results[^1].Should().Contain("consecutive identical call to change");
    }

    // ---- a tool that stands for every action --------------------------------------------------

    private static readonly LlmToolDefinition Shell =
        LlmToolDefinition.FromSchema(new Tool("shell"), "Runs a command.", Schema) with { Kind = "write", General = true };

    private static LlmToolCall Run(string command) =>
        new(new Tool("shell"), System.Text.Json.JsonDocument.Parse($$"""{"name":"{{command}}"}""").RootElement.Clone(), "c");

    private static ToolLoopGuard Guard() => new(new ToolLoopOptions(), name => ToolTraits.Of(name == "shell" ? Shell : Change));

    [Fact]
    public void Commands_that_bring_nothing_new_in_any_order_draw_a_note_and_then_one_more_is_not_run()
    {
        var guard = Guard();
        // The order of no fixed cycle a small model went round in: the test run, one file, the other, the test run twice.
        string[] seen = ["test", "cat a", "cat b"];
        foreach (var command in seen)
            guard.AfterCall(Run(command), $"output of {command}", failed: false).Action.Should().Be(LoopAction.Allow);

        string[] again = ["test", "test", "cat a", "test", "cat b", "cat a", "test", "test"];
        var actions = new List<LoopAction>();
        foreach (var command in again)
        {
            guard.BeforeCall(Run(command)).Action.Should().Be(LoopAction.Allow);
            actions.Add(guard.AfterCall(Run(command), $"output of {command}", failed: false).Action);
        }

        actions.Should().Equal([.. Enumerable.Repeat(LoopAction.Allow, 3), .. Enumerable.Repeat(LoopAction.Warn, 5)]);
        guard.BeforeCall(Run("cat b")).Action.Should().Be(LoopAction.Close);
        guard.BeforeCall(Run("sed the fix")).Action.Should().Be(LoopAction.Allow, "a command not run yet may be the way on");
    }

    [Fact]
    public void Ever_other_commands_with_the_answer_already_seen_bring_nothing_new_and_are_ended()
    {
        var guard = Guard();
        var answer = new string('-', 90) + " Ran 0 tests";
        var actions = Enumerable.Range(0, 13).Select(i => guard.AfterCall(Run($"variation {i}"), answer, failed: false).Action).ToList();

        actions[3].Should().Be(LoopAction.Allow);
        actions[4].Should().Be(LoopAction.Warn);
        guard.BeforeCall(Run("variation 14")).Action.Should().Be(LoopAction.Close);
    }

    [Fact]
    public void Changes_that_say_nothing_are_each_new()
    {
        var guard = Guard();
        for (var i = 0; i < 20; i++)
            guard.AfterCall(Run($"sed {i}"), "(no output) Exit code: 0", failed: false).Action.Should().Be(LoopAction.Allow);
    }

    [Fact]
    public void How_long_a_run_took_is_nothing_new()
    {
        var guard = Guard();
        var last = LoopAction.Allow;
        for (var i = 0; i < 5; i++)
            last = guard.AfterCall(Run("test"), $"2 failed in 0.0{i}s", failed: false).Action;

        last.Should().Be(LoopAction.Warn);
    }

    [Fact]
    public void Editing_and_testing_by_turns_is_never_held_back_however_often_the_test_says_the_same()
    {
        var guard = Guard();
        for (var i = 0; i < 20; i++)
        {
            guard.AfterCall(Run($"edit {i}"), "", failed: false).Action.Should().Be(LoopAction.Allow);
            guard.BeforeCall(Run("test")).Action.Should().Be(LoopAction.Allow);
            guard.AfterCall(Run("test"), "5 passed", failed: false).Action.Should().Be(LoopAction.Allow);
        }
        for (var i = 0; i < 20; i++)
        {
            guard.AfterCall(new LlmToolCall(new Tool("change"), Run("x").Arguments, "c"), "Changed.", failed: false);
            guard.AfterCall(Run("test"), "5 passed", failed: false).Action.Should().Be(LoopAction.Allow, "another tool made a change in between");
        }
    }
}
