using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// What an app that runs no background service drives itself: one round of the monitor and notice clocks as of now, the
/// signals that say what changed, the notices a person is owed, and the work a sub-agent's turns add, over the harness core on
/// a clock the test owns and an engine it scripts.
/// </summary>
public sealed class NativeClockTests : IAsyncLifetime
{
    private const string Plugin = "pocket";
    private const string Subject = "owner";

    private static readonly DateTimeOffset Start = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-clock-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly GatedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;
    private string _hash = "";

    public NativeClockTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        File.WriteAllText(Path.Combine(prompts, "base.gemma4-12b.md"), "BASE");
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192 },
            _engine, _clock);
        _harness = _services.GetRequiredService<LocalHarness>();
        NativeMonitors.Open(_services.GetRequiredService<TheKrystalShip.Harness.Monitors.MonitorBook>(), _harness);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => NativeHarnessEnd.EndAsync(_services, _root);

    private async Task<TReply> CallAsync<TCall, TReply>(string method, TCall call, JsonTypeInfo<TCall> request, JsonTypeInfo<TReply> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    private static readonly JsonTypeInfo<NextReply> NextType = NativeJsonContext.Default.NextReply;

    private async Task RegisterAsync()
    {
        var registered = await CallAsync(
            "profiles.register",
            new RegisterProfileCall(Plugin, new PluginProfile
            {
                Id = Plugin,
                Version = "1.0.0",
                PromptAppendix = "You run on the person's phone.",
                Permissions = [new PermissionRule { Permission = "monitor", Pattern = "*", Action = PermissionActions.Allow }],
                Tools =
                [
                    new ProfileTool
                    {
                        Name = "send_text",
                        Description = "Sends a text message.",
                        Parameters = JsonSerializer.SerializeToElement(new ToolParameters(), NativeTestJson.Default.ToolParameters),
                        Class = ToolClasses.Write,
                    },
                    new ProfileTool
                    {
                        Name = "get_status",
                        Description = "Reads a status.",
                        Parameters = JsonSerializer.SerializeToElement(new ToolParameters(), NativeTestJson.Default.ToolParameters),
                        Class = ToolClasses.Read,
                    },
                ],
            }),
            NativeJsonContext.Default.RegisterProfileCall, NativeJsonContext.Default.RegisterProfileReply);
        registered.Error.Should().BeNull();
        _hash = registered.Hash!;
    }

    private async Task<string> StartAsync(TurnRequest request)
    {
        var started = await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall, NativeJsonContext.Default.StartTurnReply);
        started.Error.Should().BeNull();
        return started.TurnId!;
    }

    private Task<string> StartMessageAsync(string conversation, string messageId, string prompt) =>
        StartAsync(new TurnRequest
        {
            MessageId = messageId,
            ProfileHash = _hash,
            ConversationId = conversation,
            Person = new TurnPerson { Subject = Subject },
            Prompt = prompt,
        });

    private async Task<long> FollowAsync(string turnId) =>
        (await CallAsync("turns.follow", new FollowCall(Plugin, turnId, 0), NativeJsonContext.Default.FollowCall, NativeJsonContext.Default.FollowReply)).Reader!.Value;

    // Reads a turn's frames until one of the type arrives, or the turn ends without it.
    private async Task<List<TurnFrame>> UntilAsync(long reader, string type, List<TurnFrame>? seen = null)
    {
        seen ??= [];
        while (seen.All(f => f.Event != type))
        {
            var next = await CallAsync("turns.next", new NextCall(reader, 20000), NativeJsonContext.Default.NextCall, NextType);
            next.Error.Should().BeNull();
            seen.AddRange(next.Frames!);
            if (next.Finished && seen.All(f => f.Event != type))
                throw new InvalidOperationException($"The turn ended without {type}: {string.Join(", ", seen.Select(f => f.Event == FrameTypes.TurnError ? f.Json : f.Event))}");
        }

        return seen;
    }

    private async Task RunToEndAsync(string turnId)
    {
        var reader = await FollowAsync(turnId);
        await UntilAsync(reader, FrameTypes.TurnFinal);
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall, NativeJsonContext.Default.DoneReply);
    }

    private async Task<IReadOnlyList<PendingInput>> InboxAsync(string conversation) =>
        (await CallAsync("inbox.list", new InboxCall(Plugin, Subject, conversation), NativeJsonContext.Default.InboxCall, NativeJsonContext.Default.InboxReply)).Inbox!.Inputs;

    private async Task<PluginWork> WorkAsync() =>
        (await CallAsync("work", new WorkCall(Plugin), NativeJsonContext.Default.WorkCall, NativeJsonContext.Default.WorkReply)).Work!;

    private async Task<DateTimeOffset?> TickAsync()
    {
        var tick = await CallAsync("clock.tick", new TickCall(), NativeJsonContext.Default.TickCall, NativeJsonContext.Default.TickReply);
        tick.Error.Should().BeNull();
        return tick.NextAt;
    }

    // The signals that arrive until the condition holds over all of those read so far.
    private async Task<List<HarnessSignal>> SignalsUntilAsync(Func<List<HarnessSignal>, bool> holds)
    {
        var seen = new List<HarnessSignal>();
        while (!holds(seen))
        {
            var next = await CallAsync("signals.next", new SignalsCall(20000), NativeJsonContext.Default.SignalsCall, NativeJsonContext.Default.SignalsReply);
            next.Error.Should().BeNull();
            seen.AddRange(next.Signals!);
        }

        return seen;
    }

    // A turn whose model makes a monitor of a time with these arguments; the profile allows it, run to its end.
    private async Task RemindAsync(string arguments, string conversation = "c1", string messageId = "m1")
    {
        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("monitor", arguments)]), new(Done: true, PromptTokens: 100, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "I will."), new(Done: true, PromptTokens: 110, ResponseTokens: 3)]);
        await RunToEndAsync(await StartMessageAsync(conversation, messageId, "remind me"));
    }

    [Fact]
    public async Task An_app_holds_a_conversation_by_messages_of_the_agent_client_protocol()
    {
        await RegisterAsync();
        _engine.Answers.Enqueue([new(Text: "It is nine."), new(Done: true, PromptTokens: 90, ResponseTokens: 4)]);
        var json = NativeJsonContext.Default;
        var connection = (await CallAsync(
            "acp.open", new AcpOpenCall(Plugin, new AcpOpening { Subject = Subject, DisplayName = "Una", Surface = true }), json.AcpOpenCall, json.AcpOpenReply)).Connection!.Value;
        foreach (var message in new[]
        {
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":2}}""",
            """{"jsonrpc":"2.0","id":2,"method":"session/prompt","params":{"sessionId":"c1","prompt":[{"type":"text","text":"What time is it?"}]}}""",
        })
            (await CallAsync("acp.send", new AcpSendCall(connection, message), json.AcpSendCall, json.DoneReply)).Error.Should().BeNull();

        var told = new List<string>();
        while (!told.Any(m => m.Contains("\"stopReason\"")))
        {
            var next = await CallAsync("acp.next", new AcpNextCall(connection, 20000), json.AcpNextCall, json.AcpNextReply);
            (next.Error, next.Ended).Should().Be((null, false));
            told.AddRange(next.Messages!);
        }

        told[0].Should().Contain("\"protocolVersion\":2");
        told.Should().Contain(m => m.Contains("It is nine."));
        told[^1].Should().Contain("\"stopReason\":\"end_turn\"");
        await CallAsync("acp.close", new AcpCloseCall(connection), json.AcpCloseCall, json.DoneReply);
        (await CallAsync("acp.next", new AcpNextCall(connection, 0), json.AcpNextCall, json.AcpNextReply)).Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task ATick_FiresWhatIsDue_AndSaysWhenTheNextOneFallsDue()
    {
        await RegisterAsync();
        await RemindAsync("""{"description":"Stretch","watch":"in 30m","prompt":"Remind me to stretch","repeat":false}""");

        // Nothing is due yet: the tick holds the wake back and says when the reminder falls due.
        (await TickAsync()).Should().Be(Start.AddMinutes(30));
        (await WorkAsync()).Queued.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(31));
        // A one-time reminder has no next time once it has fired.
        (await TickAsync()).Should().BeNull();

        var wake = (await WorkAsync()).Queued.Should().ContainSingle().Subject;
        wake.Source!.Kind.Should().Be(InputSources.Monitor);
        wake.Source.Title.Should().Be("Stretch");
        wake.ConversationId.Should().Be("c1");
    }

    [Fact]
    public async Task ARecurringReminderThatFellDueManyTimesWhileNothingRan_FiresOnce_AndTheNextTimeIsAhead()
    {
        await RegisterAsync();
        await RemindAsync("""{"description":"Water","watch":"every 10m","prompt":"Remind me to drink","repeat":false}""");

        _clock.Advance(TimeSpan.FromHours(1));
        var next = await TickAsync();

        next.Should().NotBeNull();
        next!.Value.Should().BeAfter(_clock.GetUtcNow());
        (await WorkAsync()).Queued.Should().ContainSingle(q => q.Source!.Title == "Water");
        (await InboxAsync("c1")).Should().ContainSingle("the hour holds six of its times, and the harness fires once");
    }

    [Fact]
    public async Task WhenNothingIsWatched_ATickSaysNothingIsDue()
    {
        await RegisterAsync();

        (await TickAsync()).Should().BeNull();
    }

    [Fact]
    public async Task TheSignals_SayThatAMonitorWasMade_AndThatTheWakeIsWork()
    {
        await RegisterAsync();
        await RemindAsync("""{"description":"Stretch","watch":"in 30m","prompt":"Remind me to stretch","repeat":false}""");

        // The turn that made it ended: its work, its notice and the monitor are all said by now.
        var made = await SignalsUntilAsync(s =>
            new[] { SignalTypes.ClockChanged, SignalTypes.WorkChanged, SignalTypes.NoticeDue }.All(t => s.Any(x => x.Type == t)));
        made.Where(s => s.Type == SignalTypes.ClockChanged).Should().ContainSingle("signals of a kind coalesce");

        // Everything was read: a call that waits for nothing answers nothing.
        (await CallAsync("signals.next", new SignalsCall(0), NativeJsonContext.Default.SignalsCall, NativeJsonContext.Default.SignalsReply))
            .Signals.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(31));
        await TickAsync();

        var woke = await SignalsUntilAsync(s => s.Any(x => x.Type == SignalTypes.WorkChanged));
        woke.Should().Contain(new HarnessSignal(SignalTypes.WorkChanged, Plugin));
    }

    [Fact]
    public async Task ATurnsEnd_IsANotice_ThatIsSignalled_Listed_AndRecordedTold()
    {
        await RegisterAsync();
        _engine.Answers.Enqueue([new(Text: "Done."), new(Done: true, PromptTokens: 90, ResponseTokens: 2)]);
        var turnId = await StartMessageAsync("c1", "m1", "hello");
        await RunToEndAsync(turnId);

        var signals = await SignalsUntilAsync(s => s.Any(x => x.Type == SignalTypes.NoticeDue));
        var due = signals.Single(s => s.Type == SignalTypes.NoticeDue);
        (due.Plugin, due.Subject, due.Kind, due.ConversationId, due.TurnId).Should().Be((Plugin, Subject, NoticeKinds.TurnEnded, "c1", turnId));

        var listed = await CallAsync("notices.list", new NoticesCall(Plugin, Subject), NativeJsonContext.Default.NoticesCall, NativeJsonContext.Default.NoticesReply);
        var notice = listed.Notices!.Notices.Should().ContainSingle().Subject;
        notice.Id.Should().Be(due.NoticeId);

        var told = await CallAsync("notices.told", new NoticesCall(Plugin, Subject, notice.Id), NativeJsonContext.Default.NoticesCall, NativeJsonContext.Default.DoneReply);
        told.Error.Should().BeNull();
        (await CallAsync("notices.list", new NoticesCall(Plugin, Subject), NativeJsonContext.Default.NoticesCall, NativeJsonContext.Default.NoticesReply))
            .Notices!.Notices.Should().BeEmpty();

        var unknown = await CallAsync("notices.told", new NoticesCall(Plugin, Subject, "nope"), NativeJsonContext.Default.NoticesCall, NativeJsonContext.Default.DoneReply);
        unknown.Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task AnAnswer_CarriesTheSurfaceItCameFrom_ToTheFrameAndTheHistory()
    {
        await RegisterAsync();
        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("send_text", "{}")]), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "Sent."), new(Done: true, PromptTokens: 110, ResponseTokens: 2)]);
        var turnId = await StartMessageAsync("c1", "m1", "text her");
        var reader = await FollowAsync(turnId);

        var seen = await UntilAsync(reader, FrameTypes.ToolCalled);
        var called = JsonSerializer.Deserialize(seen.Single(f => f.Event == FrameTypes.ToolCalled).Json, AgentContractsJsonContext.Default.ToolCalledFrame)!;

        // The call asks from inside itself, and waits for the person.
        var asking = CallAsync(
            "tools.ask",
            new AskCall(Plugin, turnId, called.CallId, new PermissionAskPost { Permission = "send_text", Patterns = ["*"], Title = "Send a text" }),
            NativeJsonContext.Default.AskCall, NativeJsonContext.Default.AskReply);
        seen = await UntilAsync(reader, FrameTypes.PermissionAsked, seen);
        var asked = JsonSerializer.Deserialize(seen.Single(f => f.Event == FrameTypes.PermissionAsked).Json, AgentContractsJsonContext.Default.PermissionAskedFrame)!;

        var replied = await CallAsync(
            "permissions.reply",
            new ReplyCall(Plugin, Subject, turnId, asked.Request.RequestId, new PermissionReplyPost { Reply = PermissionReplies.Once, Source = "Pocket" }),
            NativeJsonContext.Default.ReplyCall, NativeJsonContext.Default.DoneReply);
        replied.Error.Should().BeNull();
        (await asking).Decision.Should().NotBeNull();

        seen = await UntilAsync(reader, FrameTypes.PermissionReplied, seen);
        JsonSerializer.Deserialize(seen.Single(f => f.Event == FrameTypes.PermissionReplied).Json, AgentContractsJsonContext.Default.PermissionRepliedFrame)!
            .Source.Should().Be("Pocket");

        await CallAsync(
            "tools.answer", new AnswerToolCall(Plugin, turnId, called.CallId, new ToolResultPost { Text = "sent" }),
            NativeJsonContext.Default.AnswerToolCall, NativeJsonContext.Default.DoneReply);
        await UntilAsync(reader, FrameTypes.TurnFinal, seen);

        var history = await CallAsync(
            "conversations.read", new ReadConversationCall(Plugin, Subject, "c1"), NativeJsonContext.Default.ReadConversationCall,
            NativeJsonContext.Default.ReadConversationReply);
        JsonSerializer.Serialize(history.Conversation, AgentContractsJsonContext.Default.ConversationHistory).Should().Contain("\"source\":\"Pocket\"");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(SubagentTools.MaxRunning)]
    public async Task SubagentsStartedByATurn_AreQueuedWork_TheirTurnsShareOneEngineOneAtATime_AndEachReportsToItsParent(int children)
    {
        await RegisterAsync();
        var spawns = Enumerable.Range(0, children)
            .Select(i => new LiteRtLmToolCall(
                SubagentTools.Name, $$"""{"description":"Task {{i}}","prompt":"Do task {{i}}"}"""))
            .ToList();
        _engine.Answers.Enqueue([new(ToolCalls: spawns), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "Launched."), new(Done: true, PromptTokens: 110, ResponseTokens: 2)]);
        await RunToEndAsync(await StartMessageAsync("c1", "m1", "do the tasks"));

        // Each child's task waits in its inbox as work, which the app starts.
        var tasks = (await WorkAsync()).Queued.Where(q => q.Source?.Kind == InputSources.Subagent && q.ConversationId != "c1").ToList();
        tasks.Should().HaveCount(children);

        // All the children start at once; the engine holds each send at the gate.
        _engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i < children; i++)
            _engine.Answers.Enqueue([new(Text: $"Report {i}."), new(Done: true, PromptTokens: 50, ResponseTokens: 2)]);
        var turns = new List<string>();
        foreach (var task in tasks)
            turns.Add(await StartAsync(new TurnRequest
            {
                MessageId = task.MessageId,
                ConversationId = task.ConversationId,
                Person = new TurnPerson { Subject = task.Subject, DisplayName = task.DisplayName },
                InputId = task.InputId,
            }));

        await Eventually.Holds(async () => (await WorkAsync()).Running.Count == children && _engine.Started == 3, "every child runs and one has the engine");
        _engine.Active.Should().Be(1);

        _engine.Gate.SetResult();
        foreach (var turn in turns)
            await RunToEndAsync(turn);

        _engine.MaxActive.Should().Be(1, "the phone has one engine");
        // A report is put in the parent's inbox as its child's turn leaves the lane, just after the turn's last frame: the
        // turns are idle once it is there.
        await _harness.TurnsIdleAsync();
        var reports = await InboxAsync("c1");
        reports.Should().HaveCount(children);
        reports.Should().OnlyContain(i => i.MessageId.StartsWith("report_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReportThatWaitsForTheOthers_IsATimeTheTickAnswers_AndWorkOnceThatTimeHasCome()
    {
        await RegisterAsync();
        _engine.Answers.Enqueue(
        [
            new(ToolCalls:
            [
                new LiteRtLmToolCall(SubagentTools.Name, """{"description":"Mail","prompt":"Read the mail"}"""),
                new LiteRtLmToolCall(SubagentTools.Name, """{"description":"Photos","prompt":"Sort the photos"}"""),
            ]),
            new(Done: true, PromptTokens: 90, ResponseTokens: 5),
        ]);
        _engine.Answers.Enqueue([new(Text: "Launched."), new(Done: true, PromptTokens: 110, ResponseTokens: 2)]);
        await RunToEndAsync(await StartMessageAsync("c1", "m1", "do both"));
        await _harness.TurnsIdleAsync();
        await CallAsync("signals.next", new SignalsCall(0), NativeJsonContext.Default.SignalsCall, NativeJsonContext.Default.SignalsReply);

        // One of the two ends; the app has not started the other, whose task waits.
        _engine.Answers.Enqueue([new(Text: "Three letters."), new(Done: true, PromptTokens: 50, ResponseTokens: 2)]);
        var task = (await WorkAsync()).Queued.First(q => q.Source?.Kind == InputSources.Subagent);
        await RunToEndAsync(await StartAsync(new TurnRequest
        {
            MessageId = task.MessageId,
            ConversationId = task.ConversationId,
            Person = new TurnPerson { Subject = task.Subject, DisplayName = task.DisplayName },
            InputId = task.InputId,
        }));
        await _harness.TurnsIdleAsync();

        // The report is a time ahead: the app is told to run its clock, which answers when the alarm is to ring.
        (await SignalsUntilAsync(s => s.Any(x => x.Type == SignalTypes.ClockChanged))).Should().Contain(s => s.Type == SignalTypes.WorkChanged);
        (await WorkAsync()).Queued.Should().NotContain(q => q.ConversationId == "c1");
        (await TickAsync()).Should().Be(Start.AddMinutes(10));

        _clock.Advance(TimeSpan.FromMinutes(10));
        (await TickAsync()).Should().BeNull();

        (await SignalsUntilAsync(s => s.Count > 0)).Should().Contain(new HarnessSignal(SignalTypes.WorkChanged, Plugin));
        var report = (await WorkAsync()).Queued.Should().ContainSingle(q => q.ConversationId == "c1").Subject;
        report.Source!.Reports.Should().ContainSingle().Which.Text.Should().Be("Three letters.");
        await TickAsync();
        (await CallAsync("signals.next", new SignalsCall(0), NativeJsonContext.Default.SignalsCall, NativeJsonContext.Default.SignalsReply))
            .Signals.Should().BeEmpty("the end of a wait is said once");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATurnThatStartedASubagent_EndsOnItsPromise_AndOneThatStartedNone_IsSentBack(bool starts)
    {
        const string promise = "I'm on it. I'll let you know as soon as it's finished.";
        await RegisterAsync();
        var list = new LiteRtLmToolCall("todowrite", """{"todos":[{"content":"Sum up the mail","status":"pending"}]}""");
        _engine.Answers.Enqueue(
        [
            new(ToolCalls: starts ? [list, new LiteRtLmToolCall(SubagentTools.Name, """{"description":"Mail","prompt":"Read the mail"}""")] : [list]),
            new(Done: true, PromptTokens: 90, ResponseTokens: 5),
        ]);
        _engine.Answers.Enqueue([new(Text: promise), new(Done: true, PromptTokens: 110, ResponseTokens: 9)]);
        // Asked for only by a turn that is sent back: by the list, then for the promise.
        _engine.Answers.Enqueue(
        [
            new(ToolCalls: [new LiteRtLmToolCall("todowrite", """{"todos":[{"content":"Sum up the mail","status":"completed"}]}""")]),
            new(Done: true, PromptTokens: 130, ResponseTokens: 5),
        ]);
        _engine.Answers.Enqueue([new(Text: promise), new(Done: true, PromptTokens: 150, ResponseTokens: 9)]);
        _engine.Answers.Enqueue([new(Text: "Ask me again later."), new(Done: true, PromptTokens: 170, ResponseTokens: 5)]);

        await RunToEndAsync(await StartMessageAsync("c1", "m1", "what is in my mail?"));
        await _harness.TurnsIdleAsync();

        _engine.Answers.Count.Should().Be(starts ? 3 : 0);
    }

    [Fact]
    public async Task TheTurnsAreIdle_OnlyOnceATurnHasEnded()
    {
        await RegisterAsync();
        _engine.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Answers.Enqueue([new(Text: "Done."), new(Done: true, PromptTokens: 90, ResponseTokens: 2)]);
        await StartMessageAsync("c1", "m1", "hello");
        await Eventually.Holds(() => _engine.Started == 1, "the turn has the engine");

        var idle = _harness.TurnsIdleAsync();
        idle.IsCompleted.Should().BeFalse("the turn is held at the engine's gate");

        _engine.Gate.SetResult();
        await idle;
        (await WorkAsync()).Running.Should().BeEmpty();
    }

    /// <summary>An engine that answers from a script, can hold every send at a gate, and counts the sends in flight.</summary>
    private sealed class GatedEngine : ILiteRtLmEngine
    {
        private int _active;
        private int _max;
        private int _started;

        public Queue<LiteRtLmChunk[]> Answers { get; } = new();

        public TaskCompletionSource? Gate { get; set; }

        public int Active => Volatile.Read(ref _active);

        public int MaxActive => Volatile.Read(ref _max);

        public int Started => Volatile.Read(ref _started);

        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken) => Task.CompletedTask;

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            LiteRtLmChunk[] answer;
            lock (Answers)
                answer = Answers.Dequeue();
            var active = Interlocked.Increment(ref _active);
            Interlocked.Increment(ref _started);
            InterlockedMax(ref _max, active);
            try
            {
                if (Gate is { } gate)
                    await gate.Task.WaitAsync(cancellationToken);
                else
                    await Task.Yield();
                foreach (var chunk in answer)
                    yield return chunk;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref target)))
                if (Interlocked.CompareExchange(ref target, value, seen) == seen)
                    return;
        }
    }
}
