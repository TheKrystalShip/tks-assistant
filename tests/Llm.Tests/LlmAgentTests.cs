using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

public class LlmAgentTests
{
    private const string Plugin = "tests";
    private const string Conversation = "user-1:channel-2";

    private const string ToolA = "tool_a";
    private const string ToolB = "tool_b";
    private const string ToolC = "tool_c";

    private readonly ILlmClient _llm = Substitute.For<ILlmClient>();
    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();
    private readonly List<List<LlmMessage>> _seen = new();

    private LlmAgent CreateAgent()
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns("Done.");
        var options = Options.Create(new LlmAgentOptions());
        return TestContext.RoomyAgent(TestScheduler.Over(_llm), _dispatcher, _store, options);
    }

    // The loop reads the model through the chunk stream; each scripted response is replayed as the
    // stream a backend would have produced for it. The last response repeats once the script runs out.
    private void ScriptLlm(params Result<LlmResponse>[] responses)
    {
        var remaining = new Queue<Result<LlmResponse>>(responses);
        ScriptLlmAlways(() => remaining.Count > 1 ? remaining.Dequeue() : remaining.Peek());
    }

    private void ScriptLlmAlways(Func<Result<LlmResponse>> factory) =>
        _llm.ChatStreamAsync(
                Arg.Do<IReadOnlyList<LlmMessage>>(m => _seen.Add(m.ToList())),
                Arg.Any<IReadOnlyList<LlmToolDefinition>>(),
                Arg.Any<LlmRequestOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ResponseStream.Of(factory()));

    private static Result<LlmResponse> Tools(params LlmToolCall[] calls) =>
        Result.Success(new LlmResponse(null, calls));

    private static Result<LlmResponse> Text(string text) =>
        Result.Success(new LlmResponse(text, Array.Empty<LlmToolCall>()));

    private static LlmToolCall Call(string name) =>
        new(new Tool(name), ToolArguments.Of(("instance_name", "x")));

    private static AgentTurn Turn(
        IReadOnlyList<LlmToolDefinition>? tools = null,
        Func<LlmToolCall, ToolGate>? gate = null) =>
        new()
        {
            Plugin = Plugin,
            ConversationId = Conversation,
            UserPrompt = "do the thing",
            SystemPrompt = "system",
            Tools = tools ?? TestTools.Permissive,
            Gate = gate,
        };

    /// <summary>
    /// In a shared conversation the model is told who is speaking — and the record keeps the prompt
    /// exactly as it was typed. Both halves matter: the label is what stops the model conflating two
    /// people, and its absence from the record is what stops every later reader of the log inheriting
    /// a sentence nobody wrote.
    /// </summary>
    [Fact]
    public async Task ASpeaker_IsNamedToTheModel_ButNeverRecorded()
    {
        ScriptLlm(Text("It crashed twice."));

        var result = await CreateAgent().RunAsync(Turn() with { Speaker = "Alice" });

        result.IsSuccess.Should().BeTrue();
        _seen[0].Last().Content.Should().Be("Alice: do the thing");
        _store.Turns.Should().ContainSingle().Which.UserPrompt.Should().Be("do the thing");
    }

    /// <summary>
    /// Without a speaker the model-facing prompt is untouched — every one-participant conversation
    /// keeps reading exactly as it did.
    /// </summary>
    [Fact]
    public async Task WithNoSpeaker_ThePromptReachesTheModelUnlabelled()
    {
        ScriptLlm(Text("done"));

        await CreateAgent().RunAsync(Turn());

        _seen[0].Last().Content.Should().Be("do the thing");
    }

    /// <summary>
    /// A turn's context reaches the model after everything replayed and before the prompt, so a
    /// request differs from the one before it no earlier than the state that changed. It is a reading
    /// of the moment, and the record never keeps it.
    /// </summary>
    [Fact]
    public async Task Context_SitsBetweenTheHistoryAndThePrompt_AndIsNeverRecorded()
    {
        ScriptLlm(Text("first"), Text("second"));
        var agent = CreateAgent();

        await agent.RunAsync(Turn() with { Context = "The room is paused." });
        await agent.RunAsync(Turn() with { UserPrompt = "and now?", Context = "The room is playing." });

        _seen[1].Select(m => (m.Role, m.Content)).Should().Equal(
            (LlmRole.System, "system"),
            (LlmRole.User, "do the thing"),
            (LlmRole.Assistant, "first"),
            (LlmRole.System, "The room is playing."),
            (LlmRole.User, "and now?"));
        _store.Turns.Select(t => t.UserPrompt).Should().Equal("do the thing", "and now?");
    }

    [Fact]
    public async Task MultiToolCalls_AreDispatchedSequentiallyInOrder()
    {
        ScriptLlm(
            Tools(Call(ToolA)),
            Tools(Call(ToolB)),
            Tools(Call(ToolC)),
            Text("all done"));

        var result = await CreateAgent().RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be("all done");
        Received.InOrder(() =>
        {
            _ = _dispatcher.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolA)), Arg.Any<CancellationToken>());
            _ = _dispatcher.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolB)), Arg.Any<CancellationToken>());
            _ = _dispatcher.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolC)), Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// A replayed turn keeps its shape — prompt, the call it made, the reply — because the transcript
    /// is also the examples the model imitates, and a turn that called a tool replayed as prose alone
    /// teaches that the same request is answered by describing the action instead of taking it.
    /// </summary>
    [Fact]
    public async Task AReplayedTurn_CarriesTheCallItMade()
    {
        ScriptLlm(Tools(Call(ToolA)), Text("Finished."));

        await CreateAgent().RunAsync(Turn());

        _store.Messages.Select(m => m.Role).Should().Equal(
            LlmRole.User, LlmRole.Assistant, LlmRole.Tool, LlmRole.Assistant);
        _store.Messages[1].ToolCalls.Should().ContainSingle()
            .Which.Name.Should().Be(new Tool(ToolA));
        _store.Messages[3].Content.Should().Be("Finished.");
    }

    /// <summary>
    /// A call replays with its result as the model read it, under the id it read it by (decision 0111), so a
    /// follow-up works from what was read and the next request shares the prefix of this one.
    /// </summary>
    [Fact]
    public async Task AReplayedCall_CarriesItsResultAsRead_UnderItsId()
    {
        ScriptLlm(Tools(Call(ToolA)), Text("Finished."));

        await CreateAgent().RunAsync(Turn());

        var toolMessage = _store.Messages.Single(m => m.Role == LlmRole.Tool);
        toolMessage.Content.Should().Be("Done.");
        toolMessage.ToolCallId.Should().Be("tc_0");
        var recorded = _store.Turns.Should().ContainSingle().Which.Tools.Should().ContainSingle().Subject;
        recorded.Summary.Should().Be("Done.");
        recorded.CallId.Should().Be("tc_0");
        recorded.Read.Should().BeNull("what the model read is the result itself");
    }

    [Fact]
    public async Task ANewTurnsCalls_AreNumberedOnFromTheCallsTheConversationReplays()
    {
        ScriptLlm(Tools(Call(ToolA)), Text("Finished."));
        await CreateAgent().RunAsync(Turn());
        _seen.Clear();
        ScriptLlm(Tools(Call(ToolB)), Text("Again."));

        await CreateAgent().RunAsync(Turn());

        _seen.Last().Where(m => m.Role == LlmRole.Tool).Select(m => m.ToolCallId).Should().Equal("tc_0", "tc_1");
    }

    /// <summary>
    /// The buffered answer is the final text, so a rejected reply is not in it, nor in the record: only
    /// what the re-prompted round wrote is.
    /// </summary>
    [Fact]
    public async Task ARejectedReply_IsLeftOutOfTheAnswer_AndTheRecord()
    {
        ScriptLlm(Text("I stopped it."), Text("Stopping it now."));
        var asked = false;

        ReplyReview Review(string _)
        {
            if (asked)
                return ReplyReview.Accept;
            asked = true;
            return ReplyReview.Retry("call the tool", "[amended]");
        }

        var result = await CreateAgent().RunAsync(Turn() with { ReviewReply = Review });

        result.Value!.Text.Should().Be("Stopping it now.");
        _store.Messages.Last().Content.Should().Be("Stopping it now.");
        // The nudge and the reply it refers to are what the second round reads.
        _seen.Last().Should().Contain(m => m.Role == LlmRole.Assistant && m.Content == "I stopped it.");
        _seen.Last().Last().Content.Should().StartWith("<reply-review>\n").And.Contain("call the tool")
            .And.Contain("the person has not seen it").And.EndWith("</reply-review>");
    }

    /// <summary>An amendment on an accepted reply is appended to the answer and to the record.</summary>
    [Fact]
    public async Task AnAmendedReply_CarriesTheAmendment()
    {
        ScriptLlm(Text("I stopped it."));

        var result = await CreateAgent().RunAsync(Turn() with
        {
            ReviewReply = _ => ReplyReview.Amend(" [correction]"),
        });

        result.Value!.Text.Should().Be("I stopped it. [correction]");
        _store.Messages.Last().Content.Should().Be("I stopped it. [correction]");
    }

    [Fact]
    public async Task NullGate_DispatchesEveryCall()
    {
        ScriptLlm(Tools(Call(ToolA)), Text("ok"));

        await CreateAgent().RunAsync(Turn(gate: null));

        await _dispatcher.Received(1).ExecuteAsync(
            Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolA)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GateRefusal_SkipsDispatch_AndFeedsRefusalBackToModel()
    {
        ScriptLlm(Tools(Call(ToolA)), Text("understood"));

        // Refuse ToolA with a specific message.
        var gate = (LlmToolCall c) =>
            c.Name == new Tool(ToolA) ? ToolGate.Refuse("nope, not allowed") : ToolGate.Allow;

        var result = await CreateAgent().RunAsync(Turn(gate: gate));

        result.IsSuccess.Should().BeTrue();
        // The refused call must never reach the dispatcher.
        await _dispatcher.DidNotReceive().ExecuteAsync(
            Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolA)), Arg.Any<CancellationToken>());
        // The refusal string must be fed back as a tool result on the next model call.
        var lastCallMessages = _seen.Last();
        lastCallMessages.Should().Contain(m =>
            m.Role == LlmRole.Tool && m.ToolName == new Tool(ToolA) && m.Content == "nope, not allowed");
    }

    [Fact]
    public async Task GateCounterClosure_EnforcesAHostDefinedCap()
    {
        // Six tool calls in one assistant turn; host gate caps allowed dispatches at 2.
        // Each call differs, so the repeated-call guard has nothing to say and the gate decides.
        var six = Enumerable.Range(0, 6)
            .Select(i => new LlmToolCall(new Tool(ToolA), ToolArguments.Of(("instance_name", $"x{i}"))))
            .ToArray();
        ScriptLlm(Tools(six), Text("done"));

        var allowed = 0;
        var gate = (LlmToolCall _) =>
        {
            if (allowed >= 2) return ToolGate.Refuse("cap reached");
            allowed++;
            return ToolGate.Allow;
        };

        await CreateAgent().RunAsync(Turn(gate: gate));

        await _dispatcher.Received(2).ExecuteAsync(
            Arg.Is<LlmToolCall>(c => c.Name == new Tool(ToolA)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AtTheStepLimit_TheConfiguredReplyStands_WhenTheModelNeverStops()
    {
        // The model keeps requesting tools, even at the last step where tools are disabled.
        ScriptLlmAlways(() => Tools(Call(ToolA)));

        var result = await CreateAgent().RunAsync(Turn() with { Steps = 4 });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be(new LlmAgentOptions().MaxStepsReply);
    }

    [Fact]
    public async Task RoundsOfRepeats_SpendNoStep_TwiceATurnAtMost()
    {
        // Each call and answer differs, so the loop guard sees nothing repeated.
        var n = 0;
        ScriptLlmAlways(() => Tools(new LlmToolCall(new Tool(ToolA), ToolArguments.Of(("instance_name", $"x{n++}")))));
        var agent = CreateAgent();
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(_ => new ToolOutput($"Again {n}.", Repeat: true));

        await agent.RunAsync(Turn() with { Steps = 4 });

        // Three rounds the limit allows, and two more that cost nothing.
        await _dispatcher.Received(5).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RoundsOfWork_SpendTheirSteps()
    {
        var n = 0;
        ScriptLlmAlways(() => Tools(new LlmToolCall(new Tool(ToolA), ToolArguments.Of(("instance_name", $"x{n++}")))));

        await CreateAgent().RunAsync(Turn() with { Steps = 4 });

        await _dispatcher.Received(3).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  ")]
    public async Task EmptyReply_IsAnsweredAndRecordedAsEmpty_NotAsSuccess(string? content)
    {
        // A backend can end a generation having written nothing — it exhausts the context, or spends
        // the whole budget reasoning. Handing that on as an empty string reaches a person as silence.
        ScriptLlm(Result.Success(new LlmResponse(content, Array.Empty<LlmToolCall>())));

        var result = await CreateAgent().RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be(new LlmAgentOptions().EmptyReplyReply);

        var recorded = _store.Turns.Should().ContainSingle().Which;
        recorded.Outcome.Should().Be(TurnOutcome.Empty);
        recorded.Final.Should().Be(new LlmAgentOptions().EmptyReplyReply);
    }

    [Fact]
    public async Task BufferedResult_CarriesUsageFromTheFinalResponse()
    {
        var usage = new LlmUsage(1720, 130, 32768);
        ScriptLlm(Result.Success(new LlmResponse("done", Array.Empty<LlmToolCall>(), usage)));

        var result = await CreateAgent().RunAsync(Turn());

        result.Value!.Text.Should().Be("done");
        result.Value.Usage.Should().Be(usage);
        result.Value.Usage!.UsedTokens.Should().Be(1850);
    }

    /// <summary>
    /// There is one loop. The buffered answer is the stream's terminal event, and the record the turn
    /// leaves behind is the same whichever way it was asked for.
    /// </summary>
    [Fact]
    public async Task TheBufferedAnswer_IsTheStreamsFinalEvent_AndLeavesTheSameRecord()
    {
        var usage = new LlmUsage(1720, 130, 32768);
        Result<LlmResponse>[] script =
        [
            Tools(Call(ToolA), Call(ToolB)),
            Result.Success(new LlmResponse("All done.", Array.Empty<LlmToolCall>(), usage)),
        ];
        ReplyReview Review(string _) => ReplyReview.Amend(" [checked]");

        ScriptLlm(script);
        var buffered = await CreateAgent().RunAsync(Turn() with { ReviewReply = Review });

        var streamStore = new TestConversationStore();
        ScriptLlm(script);
        var streamed = new List<AgentEvent>();
        await foreach (var agentEvent in TestContext.RoomyAgent(
                           TestScheduler.Over(_llm), _dispatcher, streamStore, Options.Create(new LlmAgentOptions()))
                       .RunStreamAsync(Turn() with { ReviewReply = Review }))
            streamed.Add(agentEvent);

        var final = streamed[^1];
        final.Kind.Should().Be(AgentEventKind.Final);
        buffered.Value!.Text.Should().Be(final.Text).And.Be("All done. [checked]");
        buffered.Value.Usage.Should().Be(final.Usage).And.Be(usage);
        buffered.Value.TurnId.Should().Be(final.TurnId);

        var left = _store.Turns.Should().ContainSingle().Subject;
        var streamedRecord = streamStore.Turns.Should().ContainSingle().Subject;
        (left.Outcome, left.Iterations, left.Final, left.Usage).Should().Be(
            (streamedRecord.Outcome, streamedRecord.Iterations, streamedRecord.Final, streamedRecord.Usage));
        left.Tools.Select(t => (t.Name, t.Summary)).Should().Equal(
            streamedRecord.Tools.Select(t => (t.Name, t.Summary)));
    }

    [Fact]
    public async Task ACancelledBufferedTurn_IsRecordedAsCancelled_AndRethrown()
    {
        using var cts = new CancellationTokenSource();
        _llm.ChatStreamAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cts.Cancel();
                return ResponseStream.Of(Text("never delivered"), call.ArgAt<CancellationToken>(3));
            });

        var run = async () => await CreateAgent().RunAsync(Turn(), cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        _store.Turns.Should().ContainSingle().Which.Outcome.Should().Be(TurnOutcome.Cancelled);
    }

    [Fact]
    public async Task EveryCall_IsNamedByTheHarness_AndItsResultNamesTheCallItAnswers()
    {
        // A backend's own id is replaced with a short one the model can copy into read_result; the result
        // message the model reads next names the call it answers, so a backend that pairs by id can.
        ScriptLlm(
            Tools(Call(ToolA) with { Id = "backend-id" }, Call(ToolB)),
            Text("ok"));

        await CreateAgent().RunAsync(Turn());

        var results = _seen.Last().Where(m => m.Role == LlmRole.Tool).ToList();
        results.Select(m => m.ToolName).Should().Equal(new Tool(ToolA), new Tool(ToolB));
        results.Select(m => m.ToolCallId).Should().Equal("tc_0", "tc_1");
        var calls = _seen.Last().Single(m => m.ToolCalls is not null).ToolCalls!;
        calls.Select(c => c.Id).Should().Equal(results.Select(m => m.ToolCallId));
    }

    [Fact]
    public async Task LlmFailure_PropagatesAsFailure()
    {
        ScriptLlm(Result.Failure<LlmResponse>("backend down"));

        var result = await CreateAgent().RunAsync(Turn());

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be("backend down");
    }
}
