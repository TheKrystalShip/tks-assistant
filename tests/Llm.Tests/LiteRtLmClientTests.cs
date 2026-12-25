using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The LiteRT-LM provider: the loop's whole conversation in, one engine conversation kept open and only the
/// new message sent while the request adds to it, opened again when it does not.
/// </summary>
public sealed class LiteRtLmClientTests
{
    private static readonly LlmToolDefinition Timer = LlmToolDefinition.Create(
        new Tool("set_timer"), "Sets a timer.", new LlmToolParameter("minutes", "How long.", Type: "integer"));

    private static readonly LlmToolDefinition Torch = LlmToolDefinition.Create(new Tool("set_flashlight"), "Turns the light on or off.");

    private static LiteRtLmClient Client(ScriptedEngine engine) =>
        new(engine, new FixedWindow(8192), Options.Create(new SchedulerOptions()), NullLogger<LiteRtLmClient>.Instance);

    private static LlmToolCall Call(string tool, string arguments, string id = "call_1") =>
        new(new Tool(tool), ToolArguments.Parse(arguments), id);

    private static LlmMessage Calls(params LlmToolCall[] calls) => LlmMessage.AssistantToolCalls(calls);

    private static async Task<(string Text, List<LlmToolCall> Calls, LlmUsage? Usage)> Stream(
        LiteRtLmClient client, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null, LlmRequestOptions? options = null)
    {
        var text = "";
        var calls = new List<LlmToolCall>();
        LlmUsage? usage = null;
        await foreach (var chunk in client.ChatStreamAsync(messages, tools ?? [Timer], options))
        {
            text += chunk.ContentDelta;
            calls.AddRange(chunk.ToolCalls ?? []);
            usage = chunk.Usage ?? usage;
        }

        return (text, calls, usage);
    }

    [Fact]
    public async Task TheFirstRequest_OpensTheConversation_WithTheInstructionAndTools_AndSendsThePersonsMessage()
    {
        var engine = new ScriptedEngine(Answer.Text("Hello."));
        var client = Client(engine);

        var (text, _, usage) = await Stream(client, [LlmMessage.System("You are an assistant."), LlmMessage.User("hi")]);

        text.Should().Be("Hello.");
        engine.Opens.Should().ContainSingle();
        engine.Opens[0].SystemInstruction.Should().Be("You are an assistant.");
        engine.Opens[0].Tools.Should().ContainSingle(t => t.Name == "set_timer");
        engine.Opens[0].Tools[0].ParametersJson.Should().Be(Timer.ParametersSchema.GetRawText()).And.Contain("\"minutes\"");
        engine.Opens[0].Messages.Should().BeEmpty();
        engine.Sent.Should().ContainSingle().Which.Should().BeEquivalentTo(new LiteRtLmMessage(LiteRtLmMessage.User, "hi"));
        usage.Should().Be(new LlmUsage(120, 4, 8192));
    }

    [Fact]
    public async Task TheReasoning_StreamsApartFromTheText()
    {
        var engine = new ScriptedEngine(new Answer([new(Thinking: "15 minutes before 09:00 is 08:45."), new(Text: "08:45."), Answer.Finished]));
        var client = Client(engine);

        var thought = "";
        var text = "";
        await foreach (var chunk in client.ChatStreamAsync([LlmMessage.System("S"), LlmMessage.User("when?")], [Timer]))
        {
            thought += chunk.ThinkingDelta;
            text += chunk.ContentDelta;
        }

        thought.Should().Be("15 minutes before 09:00 is 08:45.");
        text.Should().Be("08:45.");
    }

    [Fact]
    public async Task ACallsResults_GoToTheOpenConversation_AsOneMessage()
    {
        var engine = new ScriptedEngine(
            Answer.Calls(new LiteRtLmToolCall("set_timer", """{"minutes":5}""")),
            Answer.Text("Done."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("set a timer for 5 minutes") };

        var (_, calls, _) = await Stream(client, request);
        calls.Should().ContainSingle();
        calls[0].Name.Should().Be(new Tool("set_timer"));
        calls[0].GetInt("minutes").Should().Be(5);
        calls[0].Id.Should().NotBeNullOrEmpty();

        request.Add(Calls(calls[0]));
        request.Add(LlmMessage.Tool(calls[0].Name, """{"set":"5 minutes"}""", calls[0].Id));
        var (text, _, _) = await Stream(client, request);

        text.Should().Be("Done.");
        engine.Opens.Should().ContainSingle();
        client.Continued.Should().Be(1);
        engine.Sent[1].Role.Should().Be(LiteRtLmMessage.ToolRole);
        engine.Sent[1].ToolResponses.Should().Equal(new LiteRtLmToolResponse("set_timer", """{"set":"5 minutes"}"""));
    }

    [Fact]
    public async Task TheNextTurn_AfterATurnThatCalledToolsAndRepliedWithNothing_ContinuesTheConversation()
    {
        // The model often answers a call's result with no words; the loop keeps no reply for that turn, and
        // the engine holds an empty model message. Both pass it over.
        var engine = new ScriptedEngine(
            Answer.Calls(new LiteRtLmToolCall("set_flashlight", "{}")),
            Answer.Text(""),
            Answer.Text("It is off."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("turn on the flashlight") };

        var (_, calls, _) = await Stream(client, request, [Torch]);
        request.Add(Calls(calls[0]));
        request.Add(LlmMessage.Tool(calls[0].Name, """{"on":true}""", calls[0].Id));
        await Stream(client, request, [Torch]);

        // The next turn replays the past one as the store keeps it: its calls with other ids, no reply.
        var replayed = new List<LlmMessage>
        {
            LlmMessage.System("S"),
            LlmMessage.User("turn on the flashlight"),
            Calls(Call("set_flashlight", "{}", "stored_1")),
            LlmMessage.Tool(new Tool("set_flashlight"), """{"on":true}""", "stored_1"),
            LlmMessage.User("is it on?"),
        };
        var (text, _, _) = await Stream(client, replayed, [Torch]);

        text.Should().Be("It is off.");
        engine.Opens.Should().ContainSingle();
        engine.Sent[^1].Should().BeEquivalentTo(new LiteRtLmMessage(LiteRtLmMessage.User, "is it on?"));
    }

    [Fact]
    public async Task TheNextTurn_ContinuesTheConversation_ThatReplaysThePersonsMessageWithTheReminderItWasSentWith()
    {
        var engine = new ScriptedEngine(Answer.Text("Two events."), Answer.Text("Friday."));
        var client = Client(engine);

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("my week?\n\n<system-reminder>\nThe time is 22:35.\n</system-reminder>")]);
        var (text, _, _) = await Stream(client,
        [
            LlmMessage.System("S"),
            LlmMessage.User("my week?\n\n<system-reminder>\nThe time is 22:35.\n</system-reminder>"),
            LlmMessage.Assistant("Two events."),
            LlmMessage.User("which day?\n\n<system-reminder>\nThe time is 22:36.\n</system-reminder>"),
        ]);

        text.Should().Be("Friday.");
        engine.Opens.Should().ContainSingle();
        client.Continued.Should().Be(1);
        engine.Sent[^1].Text.Should().StartWith("which day?");
    }

    private static LlmRequestOptions OpensAt(int turnStart) => new() { TurnStart = turnStart };

    [Fact]
    public async Task TheNextTurn_GoesOnFromATurnTheEngineHolds_AsTheModelReadIt_ThoughItWasRecordedOtherwise()
    {
        var engine = new ScriptedEngine(Answer.Text("I can search for that."), Answer.Text("Here are three ideas."), Answer.Text("Gardening ones."));
        var client = Client(engine);

        // A turn whose first reply a check sent back with a note: the engine holds the draft and the note.
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("gift ideas?")], options: OpensAt(1));
        await Stream(client,
        [
            LlmMessage.System("S"), LlmMessage.User("gift ideas?"), LlmMessage.Assistant("I can search for that."),
            LlmMessage.User("Your previous reply stopped on a promise to look."),
        ], options: OpensAt(1));

        // The next turn replays the turn as recorded: the request and its final reply, corrected.
        var (text, _, _) = await Stream(client,
        [
            LlmMessage.System("S"), LlmMessage.User("gift ideas?"), LlmMessage.Assistant("Here are some ideas."), LlmMessage.User("for a gardener?"),
        ], options: OpensAt(3));

        text.Should().Be("Gardening ones.");
        engine.Opens.Should().ContainSingle();
        engine.Sent[^1].Text.Should().Be("for a gardener?");
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task TheNextTurn_OpensTheConversationAgain_OnlyWhenAResultTheEngineHoldsWasClearedToMakeRoom(bool cleared, int opens)
    {
        var engine = new ScriptedEngine(Answer.Calls(new LiteRtLmToolCall("recall", "{}")), Answer.Text("On 13 February."), Answer.Text("0117 496 0144."));
        var client = Client(engine);
        var asked = LlmMessage.User("when does it end?");
        var call = Calls(Call("recall", "{}", "call_a"));
        var result = LlmMessage.Tool(new Tool("recall"), "The whole policy.", "call_a");
        await Stream(client, [LlmMessage.System("S"), asked], options: OpensAt(1));
        await Stream(client, [LlmMessage.System("S"), asked, call, result], options: OpensAt(1));

        var replayed = cleared ? result.Shortened("[recall] (17 chars result)") : result;
        await Stream(
            client, [LlmMessage.System("S"), asked, call, replayed, LlmMessage.Assistant("On 13 February."), LlmMessage.User("and the number?")], options: OpensAt(5));

        engine.Opens.Should().HaveCount(opens);
        engine.Sent[^1].Text.Should().Be("and the number?");
        if (cleared)
            engine.Opens[^1].Messages.SelectMany(m => m.ToolResponses ?? []).Should().ContainSingle().Which.Content.Should().Contain("17 chars result");
    }

    [Fact]
    public async Task ARetryOfTheTurnTheEngineHolds_OrAnEarlierMessageChanged_OpensTheConversationAgain()
    {
        var engine = new ScriptedEngine(Answer.Text("A."), Answer.Text("B."), Answer.Text("C."), Answer.Text("D."));
        var client = Client(engine);

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first")], options: OpensAt(1));
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), LlmMessage.User("second")], options: OpensAt(3));
        engine.Opens.Should().ContainSingle();

        // The second message sent again in a branch: the engine holds the turn being replaced.
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), LlmMessage.User("second, again")], options: OpensAt(3));
        engine.Opens.Should().HaveCount(2);

        // A summary in place of the first turn.
        await Stream(client,
        [
            LlmMessage.System("S"), LlmMessage.User("Summary of the earlier turns."), LlmMessage.Assistant("C."), LlmMessage.User("third"),
        ], options: OpensAt(3));
        engine.Opens.Should().HaveCount(3);
    }

    [Fact]
    public async Task AHeldMessageThatOnlyStartsLikeTheReplayedOne_OpensTheConversationAgain()
    {
        var engine = new ScriptedEngine(Answer.Text("A."), Answer.Text("B."));
        var client = Client(engine);

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("turn it up")]);
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("turn"), LlmMessage.Assistant("A."), LlmMessage.User("again")]);

        engine.Opens.Should().HaveCount(2);
    }

    [Fact]
    public async Task AWarmUp_OpensTheConversation_AndSendsNothing_SoTheFirstTurnContinuesIt()
    {
        var engine = new ScriptedEngine(Answer.Text("Hello."));
        var client = Client(engine);

        var warmed = await client.ChatAsync(
            [LlmMessage.System("S"), LlmMessage.User(new SchedulerOptions().WarmupMessage)], [Timer], new LlmRequestOptions { MaxTokens = 1 });
        warmed.IsSuccess.Should().BeTrue();
        engine.Opens.Should().ContainSingle();
        engine.Sent.Should().BeEmpty();

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("hi")]);
        engine.Opens.Should().ContainSingle();
        client.Continued.Should().Be(1);
        engine.Sent.Should().ContainSingle().Which.Text.Should().Be("hi");
    }

    private static readonly LlmRequestOptions WarmsConversation = new() { MaxTokens = 1, WarmsConversation = true };

    private static LlmMessage Placeholder => LlmMessage.User(new SchedulerOptions().WarmupMessage);

    [Fact]
    public async Task AConversationWarmUp_OpensTheConversationWithItsHistory_ReadNow_AndTheNextMessageIsSentAlone()
    {
        var engine = new ScriptedEngine(Answer.Text("Bananas are yellow."));
        var client = Client(engine);
        List<LlmMessage> earlier = [LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A.")];

        (await client.ChatAsync([.. earlier, Placeholder], [Timer], WarmsConversation)).IsSuccess.Should().BeTrue();

        var opened = engine.Opens.Should().ContainSingle().Subject;
        opened.Prefill.Should().BeTrue();
        opened.Messages.Select(m => m.Text).Should().Equal("first", "A.");
        engine.Sent.Should().BeEmpty("the placeholder is not sent");

        await Stream(client, [.. earlier, LlmMessage.User("next")]);
        engine.Opens.Should().ContainSingle();
        engine.Sent.Should().ContainSingle().Which.Text.Should().Be("next");
    }

    [Fact]
    public async Task AConversationWarmUp_OfWhatTheOpenConversationGoesOnTo_OpensNothing()
    {
        var engine = new ScriptedEngine(Answer.Text("A."), Answer.Text("B."));
        var client = Client(engine);
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first")]);

        await client.ChatAsync([LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), Placeholder], [Timer], WarmsConversation);

        engine.Opens.Should().ContainSingle().Which.Prefill.Should().BeFalse();
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), LlmMessage.User("next")]);
        engine.Opens.Should().ContainSingle();
        engine.Sent.Select(m => m.Text).Should().Equal("first", "next");
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(null, 1)]
    public async Task AConversationWarmUp_ReadsAConversationAgain_OnlyWhenTheEngineSaysThatNoneIsOpen(bool? open, int opens)
    {
        var engine = new ScriptedEngine(Answer.Text("A."), Answer.Text("B."));
        var client = Client(engine);
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first")]);

        engine.Reading = new LiteRtLmReading("/model", "plain", HeldTokens: null, open);
        await client.ChatAsync([LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), Placeholder], [Timer], WarmsConversation);

        engine.Opens.Should().HaveCount(opens);
        engine.Opens[^1].Prefill.Should().Be(opens == 2);
        engine.Opens[^1].Messages.Select(m => m.Text).Should().Equal(opens == 2 ? ["first", "A."] : []);
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first"), LlmMessage.Assistant("A."), LlmMessage.User("next")]);
        engine.Opens.Should().HaveCount(opens, "what the warm-up read is what the message goes on from");
        engine.Sent.Select(m => m.Text).Should().Equal("first", "next");
    }

    [Fact]
    public async Task AConversationWarmUp_OfAnOpeningTheHostPutOff_ReadsIt()
    {
        var engine = new ScriptedEngine(Answer.Text("A.")) { Reading = new LiteRtLmReading("/model", "plain", Open: false) };
        var client = Client(engine);
        await client.ChatAsync([LlmMessage.System("S"), Placeholder], [Timer], new LlmRequestOptions { MaxTokens = 1 });

        await client.ChatAsync([LlmMessage.System("S"), Placeholder], [Timer], WarmsConversation);

        engine.Opens.Select(o => o.Prefill).Should().Equal(false, true);
    }

    [Fact]
    public async Task AConversationWarmUp_AfterTheInstructionChanged_OpensItAgainReadNow()
    {
        var engine = new ScriptedEngine(Answer.Text("A."));
        var client = Client(engine);
        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first")]);

        await client.ChatAsync(
            [LlmMessage.System("S, with a note remembered"), LlmMessage.User("first"), LlmMessage.Assistant("A."), Placeholder], [Timer], WarmsConversation);

        engine.Opens.Should().HaveCount(2);
        engine.Opens[1].Prefill.Should().BeTrue();
        engine.Opens[1].SystemInstruction.Should().Be("S, with a note remembered");
    }

    [Fact]
    public async Task AnotherInstruction_OtherTools_OrAHistoryThatDiffers_OpenTheConversationAgain_FromTheRequest()
    {
        var engine = new ScriptedEngine(Answer.Text("A."), Answer.Text("B."), Answer.Text("C."), Answer.Text("D."));
        var client = Client(engine);
        List<LlmMessage> Turn(string system, string earlier) =>
            [LlmMessage.System(system), LlmMessage.User(earlier), LlmMessage.Assistant("A."), LlmMessage.User("next")];

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("first")]);
        await Stream(client, Turn("S, with a note remembered", "first"));
        await Stream(client, Turn("S, with a note remembered", "first"), [Timer, Torch]);
        await Stream(client, Turn("S, with a note remembered", "a first message edited"), [Timer, Torch]);

        engine.Opens.Should().HaveCount(4);
        client.Continued.Should().Be(0);
        engine.Opens[^1].Messages.Should().BeEquivalentTo(new[]
        {
            new LiteRtLmMessage(LiteRtLmMessage.User, "a first message edited"),
            new LiteRtLmMessage(LiteRtLmMessage.Model, "A."),
        });
        engine.Sent[^1].Should().BeEquivalentTo(new LiteRtLmMessage(LiteRtLmMessage.User, "next"));
    }

    [Fact]
    public async Task AHistoryOpenedAgain_GroupsEachCallsResults_AndKeepsTheCalls()
    {
        var engine = new ScriptedEngine(Answer.Text("Both set."));
        var client = Client(engine);

        await Stream(client,
        [
            LlmMessage.System("S"),
            LlmMessage.User("two timers"),
            Calls(Call("set_timer", """{"minutes":5}""", "a"), Call("set_timer", """{"minutes":10}""", "b")),
            LlmMessage.Tool(new Tool("set_timer"), "5 set", "a"),
            LlmMessage.Tool(new Tool("set_timer"), "10 set", "b"),
            LlmMessage.Assistant("Both set."),
            LlmMessage.User("thanks"),
        ]);

        var opened = engine.Opens.Single().Messages;
        opened.Select(m => m.Role).Should().Equal(LiteRtLmMessage.User, LiteRtLmMessage.Model, LiteRtLmMessage.ToolRole, LiteRtLmMessage.Model);
        opened[1].ToolCalls!.Select(c => c.ArgumentsJson).Should().Equal("""{"minutes":5}""", """{"minutes":10}""");
        opened[2].ToolResponses.Should().Equal(new LiteRtLmToolResponse("set_timer", "5 set"), new LiteRtLmToolResponse("set_timer", "10 set"));
    }

    [Fact]
    public async Task AnUnreadableCall_OpensTheConversationAgain_AndTellsTheModel_ThenTheNextRequestOpensItFresh()
    {
        var engine = new ScriptedEngine(
            Answer.Unreadable(),
            Answer.Calls(new LiteRtLmToolCall("set_timer", """{"minutes":5}""")),
            Answer.Text("Done."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("set a timer for 5 minutes") };

        var (_, calls, _) = await Stream(client, request);

        calls.Should().ContainSingle();
        engine.Opens.Should().HaveCount(2);
        engine.Sent[^1].Should().BeEquivalentTo(new LiteRtLmMessage(LiteRtLmMessage.User, LiteRtLmClient.UnreadableCallNote));

        // The engine holds the note the loop's history does not, so the next request opens it from the request.
        request.Add(Calls(calls[0]));
        request.Add(LlmMessage.Tool(calls[0].Name, "set", calls[0].Id));
        await Stream(client, request);
        engine.Opens.Should().HaveCount(3);
    }

    [Fact]
    public async Task ARequestThatForbidsCalls_KeepsTheText_AndLeavesTheCallsOut_ThenOpensFresh()
    {
        var engine = new ScriptedEngine(
            Answer.TextAndCalls("I have done what I could.", new LiteRtLmToolCall("set_timer", "{}")),
            Answer.Text("Fine."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("go on") };

        var (text, calls, _) = await Stream(client, request, options: new LlmRequestOptions { ToolChoice = "none" });

        text.Should().Be("I have done what I could.");
        calls.Should().BeEmpty();
        request.Add(LlmMessage.Assistant(text));
        request.Add(LlmMessage.User("ok"));
        await Stream(client, request);
        engine.Opens.Should().HaveCount(2);
    }

    [Fact]
    public async Task AFailedAnswer_IsAFailure_AndTheNextRequestOpensTheConversationAgain()
    {
        var engine = new ScriptedEngine(Answer.Failed("out of memory"), Answer.Text("Hi."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("hi") };

        var failed = await client.ChatAsync(request, [Timer]);
        failed.IsFailure.Should().BeTrue();
        failed.Error.Should().Be("out of memory");

        var answered = await client.ChatAsync(request, [Timer]);
        answered.Value!.Content.Should().Be("Hi.");
        engine.Opens.Should().HaveCount(2);
    }

    // LiteRT-LM's own words, for a message that no longer fits the open conversation and for one that was read whole.
    [Theory]
    [InlineData("Status Code: 8. Message: Prefill input length exceeds available state entries (remaining capacity: 366).", null)]
    [InlineData("Status Code: 8. Message: Not enough space left in the context window for the input: 8034 tokens in the context + 356 input tokens >= 8192 max number of tokens.", 8390)]
    [InlineData("RESOURCE_EXHAUSTED: Input token ids are too long. Exceeding the maximum number of tokens allowed: 8350 >= 8192 [type.googleapis.com/odml.litert_lm.ContextLimitReached='']", null)]
    [InlineData("INTERNAL: Chosen prefill work group size exceeds available state entries (12).", null)]
    [InlineData("INTERNAL: Input sequence length (900) plus current step (7500) exceeds max sequence length (8192).", null)]
    [InlineData("OUT_OF_RANGE: Maximum kv-cache size reached.", null)]
    [InlineData("OUT_OF_RANGE: Max number of tokens reached, context window out of bounds", null)]
    public async Task AMessageThatNoLongerFits_IsARequestTooLargeForTheWindow(string words, int? promptTokens)
    {
        var client = Client(new ScriptedEngine(Answer.Failed(words), Answer.Failed(words)));
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("hi") };

        var refused = await FluentActions.Awaiting(() => Stream(client, request)).Should().ThrowAsync<ContextExceededException>();
        refused.Which.PromptTokens.Should().Be(promptTokens);

        var asked = await client.ChatAsync(request, [Timer]);
        asked.Error.Should().Be(ContextExceededException.UserMessage);
    }

    [Fact]
    public async Task AWindowThatFillsWhileTheModelWrites_CutsTheReplyThere_AndTheNextRequestOpensAConversation()
    {
        var engine = new ScriptedEngine(Answer.CutOff("One, two, "), Answer.Text("Hi."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("count") };

        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in client.ChatStreamAsync(request))
            chunks.Add(chunk);

        string.Concat(chunks.Select(c => c.ContentDelta)).Should().Be("One, two, ");
        chunks[^1].Done.Should().BeTrue();
        chunks[^1].FinishReason.Should().Be(FinishReasons.Window);
        (await Stream(client, [.. request, LlmMessage.Assistant("One, two, "), LlmMessage.User("hi")])).Text.Should().Be("Hi.");
        engine.Opens.Should().HaveCount(2, "a conversation that is full goes on in nothing");
    }

    // The engine stops at the window's end, and at the most a step may write, as it stops at the end of a reply.
    [Theory]
    [InlineData(7_700, 492, FinishReasons.Window, 2)]
    [InlineData(7_600, 100, FinishReasons.Length, 1)]
    [InlineData(7_600, 99, null, 1)]
    public async Task AReplyTheEngineStoppedAtALimit_IsReadAsCutOff(int promptTokens, int responseTokens, string? reason, int opens)
    {
        var engine = new ScriptedEngine(Answer.Counted("One, two, ", promptTokens, responseTokens), Answer.Text("Hi."));
        var client = Client(engine);
        var request = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("count") };

        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in client.ChatStreamAsync(request, [Timer], new LlmRequestOptions { MaxTokens = reason == FinishReasons.Window ? 2_048 : 100 }))
            chunks.Add(chunk);

        chunks[^1].FinishReason.Should().Be(reason);
        chunks[^1].Usage!.UsedTokens.Should().Be(promptTokens + responseTokens);
        await Stream(client, [.. request, LlmMessage.Assistant("One, two, "), LlmMessage.User("hi")]);
        engine.Opens.Should().HaveCount(opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWindowThatFillsBeforeAWordIsWritten_IsARequestTooLargeForIt(bool saysNothing)
    {
        var client = Client(new ScriptedEngine(saysNothing ? Answer.Counted("", 8_192, 0) : Answer.Failed(Answer.Full)));

        await FluentActions.Awaiting(() => Stream(client, [LlmMessage.System("S"), LlmMessage.User("count")])).Should().ThrowAsync<ContextExceededException>();
    }

    [Fact]
    public async Task AConversationTooLargeToOpen_IsRefusedAsSuch_AndLeavesNoneOpen()
    {
        var engine = new ScriptedEngine(Answer.Text("Hi."), Answer.Text("Shorter."))
        {
            Refuses = c => c.Messages.Count > 2
                ? "Failed to create conversation: RESOURCE_EXHAUSTED: Input token ids are too long. Exceeding the maximum number of tokens allowed: 8350 >= 8192"
                : null,
        };
        var client = Client(engine);
        var small = new List<LlmMessage> { LlmMessage.System("S"), LlmMessage.User("hi") };
        await Stream(client, small);

        var large = new List<LlmMessage>
        {
            LlmMessage.System("S"), LlmMessage.User("a"), LlmMessage.Assistant("b"), LlmMessage.User("c"), LlmMessage.Assistant("d"), LlmMessage.User("e"),
        };
        await FluentActions.Awaiting(() => Stream(client, large)).Should().ThrowAsync<ContextExceededException>();

        // The engine closed what was open before, so what would have gone on in it is opened again.
        var next = await Stream(client, [.. small, LlmMessage.Assistant("Hi."), LlmMessage.User("go on")]);
        next.Text.Should().Be("Shorter.");
        engine.Opens.Should().HaveCount(3);
    }

    [Fact]
    public async Task APicture_GoesWithThePersonsMessage()
    {
        var engine = new ScriptedEngine(Answer.Text("A cat."));
        var client = Client(engine);
        var picture = new LlmImage("image/png", [1, 2, 3], "cat.png");

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("what is this?", [picture])]);

        engine.Sent[0].Images.Should().ContainSingle().Which.Bytes.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData("gemma4", "e2b", true)]
    [InlineData(null, null, false)]
    public async Task AConversation_OpensWithTheProfilesSampling_OrNoneWhenTheProfileDoesNotNameItAll(string? family, string? variant, bool named)
    {
        var engine = new ScriptedEngine(Answer.Text("Hello."));
        var model = ModelProfileSource.Declared(family, variant, LlmProvider.LiteRtLm);
        var client = new LiteRtLmClient(
            engine, new FixedWindow(8192), Options.Create(new SchedulerOptions()), NullLogger<LiteRtLmClient>.Instance, model: model);

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("hi")]);

        engine.Opens.Should().ContainSingle().Which.Sampling.Should().Be(
            named ? new LiteRtLmSampling(model.Profile.TopK!.Value, model.Profile.TopP!.Value, model.Profile.Temperature) : null);
    }

    [Fact]
    public async Task ARequestWithoutThinking_OpensItsOwnConversation_AndTheNextTurnOpensOneThatMayThink()
    {
        var engine = new ScriptedEngine(Answer.Text("One."), Answer.Text("Two."), Answer.Text("Three."));
        var client = Client(engine);
        IReadOnlyList<LlmMessage> request = [LlmMessage.System("S"), LlmMessage.User("hi")];

        await Stream(client, request);
        await Stream(client, [.. request, LlmMessage.Assistant("One."), LlmMessage.User("and?")], options: new LlmRequestOptions { WithoutThinking = true });
        await Stream(client, [.. request, LlmMessage.Assistant("One."), LlmMessage.User("and?"), LlmMessage.Assistant("Two."), LlmMessage.User("so?")]);

        engine.Opens.Select(o => o.WithoutThinking).Should().Equal(false, true, false);
    }

    [Fact]
    public async Task TheFirstOpeningIsKept_AndAnotherTakesItsPlaceOnlyWhenItComesAgain()
    {
        var engine = new ScriptedEngine([.. Enumerable.Range(0, 7).Select(_ => Answer.Text("Yes."))]);
        var client = Client(engine);

        foreach (var system in new[] { "S", "once", "S", "new", "new", "S", "new" })
            await Stream(client, [LlmMessage.System(system), LlmMessage.User("hi")]);

        engine.Opens.Select(o => o.Keep).Should().Equal(true, false, true, false, true, false, true);
    }

    [Fact]
    public async Task AConversationWithHistory_AndTheHarnessesOwnWork_AreNotKept()
    {
        var engine = new ScriptedEngine(Answer.Text("Yes."), Answer.Text("Yes."));
        var client = Client(engine);

        await Stream(client, [LlmMessage.System("S"), LlmMessage.User("a"), LlmMessage.Assistant("b"), LlmMessage.User("c")]);
        await Stream(client, [LlmMessage.System("Summarise"), LlmMessage.User("x")], options: new LlmRequestOptions { WithoutThinking = true });

        engine.Opens.Select(o => o.Keep).Should().Equal(false, false);
    }

    [Fact]
    public void TheEnginesRecords_RoundTripThroughTheirRegisteredContext()
    {
        var conversation = new LiteRtLmConversation("S", [new LiteRtLmTool("t", "d", """{"type":"object"}""")],
            [new LiteRtLmMessage(LiteRtLmMessage.Model, "x", ToolCalls: [new LiteRtLmToolCall("t", "{}")])], Sampling: new LiteRtLmSampling(64, 0.95, 1.0));
        var chunk = new LiteRtLmChunk(Done: true, PromptTokens: 3, ResponseTokens: 1);

        var json = JsonSerializer.Serialize(conversation, LiteRtLmJsonContext.Default.LiteRtLmConversation);
        JsonSerializer.Deserialize(json, LiteRtLmJsonContext.Default.LiteRtLmConversation).Should().BeEquivalentTo(conversation);
        json.Should().Contain("\"systemInstruction\"").And.NotContain("toolResponses");
        JsonSerializer.Deserialize(JsonSerializer.Serialize(chunk, LiteRtLmJsonContext.Default.LiteRtLmChunk), LiteRtLmJsonContext.Default.LiteRtLmChunk)
            .Should().Be(chunk);
    }

    [Fact]
    public void TheProvider_IsRegistered_WithNoSlots_AndTheEnginesPictures()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Provider"] = "LiteRtLm",
            ["Llm:ContextWindow"] = "8192",
            ["Conversation:DatabasePath"] = Path.Combine(Path.GetTempPath(), "never-opened.db"),
        }).Build();
        var engine = new ScriptedEngine { Pictures = new ImageInput(true, 260) };
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILiteRtLmEngine>(engine)
            .AddLocalLlm(configuration)
            .BuildServiceProvider();

        services.GetRequiredService<ILlmClient>().Should().BeOfType<LiteRtLmClient>();
        services.GetRequiredService<IBackendTopology>().Should().BeOfType<NoSlotsTopology>();
        services.GetRequiredService<ILlmContextWindow>().Current.Should().Be(8192);
        services.GetRequiredService<ILlmImageInput>().Current.Should().Be(new ImageInput(true, 260));
        services.GetRequiredService<IOptions<SchedulerOptions>>().Value.Concurrency.Should().Be(1);
    }

    [Fact]
    public async Task AnAnswerStopped_WhileTheEngineAnswers_IsACancellation_NotAFailure()
    {
        using var stop = new CancellationTokenSource();
        var client = new LiteRtLmClient(
            new StoppedEngine(stop), new FixedWindow(8192), Options.Create(new SchedulerOptions()), NullLogger<LiteRtLmClient>.Instance);

        var stream = async () =>
        {
            await foreach (var _ in client.ChatStreamAsync([LlmMessage.System("S"), LlmMessage.User("hi")], [Timer], cancellationToken: stop.Token))
            {
            }
        };

        await stream.Should().ThrowAsync<OperationCanceledException>();
    }

    // The person stops the answer as the engine starts it, and the engine ends its work with an error of its own.
    private sealed class StoppedEngine(CancellationTokenSource stop) : ILiteRtLmEngine
    {
        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await stop.CancelAsync();
            yield return new LiteRtLmChunk(Failure: LiteRtLmChunk.EngineFailed, Message: "The engine's host threw.");
        }
    }

    // ---- the engine, scripted -------------------------------------------------------------------

    private sealed record Answer(IReadOnlyList<LiteRtLmChunk> Chunks)
    {
        public static Answer Text(string text) => new([new(Text: text), Finished]);

        public static Answer Calls(params LiteRtLmToolCall[] calls) => new([new(ToolCalls: calls), Finished]);

        public static Answer TextAndCalls(string text, params LiteRtLmToolCall[] calls) => new([new(Text: text), new(ToolCalls: calls), Finished]);

        public static Answer Unreadable() => new([new(Failure: LiteRtLmChunk.UnreadableToolCall, Message: "Failed to parse tool calls")]);

        public const string Full = "INTERNAL: Max number of tokens reached, the context window is full.";

        public static Answer CutOff(string text) => new([new(Text: text), new(Failure: LiteRtLmChunk.EngineFailed, Message: Full)]);

        public static Answer Counted(string text, int promptTokens, int responseTokens) =>
            new([new(Text: text), new(Done: true, PromptTokens: promptTokens, ResponseTokens: responseTokens)]);

        public static Answer Failed(string message) => new([new(Failure: LiteRtLmChunk.EngineFailed, Message: message)]);

        public static LiteRtLmChunk Finished => new(Done: true, PromptTokens: 120, ResponseTokens: 4);
    }

    private sealed class ScriptedEngine(params Answer[] answers) : ILiteRtLmEngine
    {
        private readonly Queue<Answer> _answers = new(answers);

        public List<LiteRtLmConversation> Opens { get; } = [];

        public LiteRtLmReading Reading { get; set; } = LiteRtLmReading.Unknown;

        public Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Reading);

        public List<LiteRtLmMessage> Sent { get; } = [];

        public ImageInput Pictures { get; init; } = ImageInput.None;

        /// <summary>The words an opening fails with; null for one that opens.</summary>
        public Func<LiteRtLmConversation, string?> Refuses { get; init; } = _ => null;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
        {
            Opens.Add(conversation);
            return Refuses(conversation) is { } words ? Task.FromException(new LiteRtLmException(words)) : Task.CompletedTask;
        }

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sent.Add(message);
            await Task.Yield();
            foreach (var chunk in _answers.Dequeue().Chunks)
                yield return chunk;
        }
    }

    private sealed class FixedWindow(int tokens) : ILlmContextWindow
    {
        public int Current => tokens;

        public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(tokens);
    }
}
