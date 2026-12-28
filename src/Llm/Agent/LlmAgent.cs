using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Drives the model↔tool agent loop. Application-agnostic: the host supplies the
/// tools and system prompt via <see cref="AgentTurn"/>; this loop
/// only knows how to call the model, dispatch tool calls, feed results
/// back, and persist the conversation.
///
/// One loop: <see cref="RunStreamAsync"/> is the implementation, and <see cref="RunAsync"/> reads the
/// buffered answer off the same stream, so the two can never behave differently.
///
/// A tool call is repaired before it is gated or dispatched: a name differing from an offered tool's
/// only in case is mapped to it, and the arguments are coerced and validated against the tool's JSON
/// Schema. A call to an unknown tool and one whose input still fails the schema are answered with an
/// error result the model reads and can correct, never dispatched and never a failed turn.
///
/// The turn runs until the model answers. Hermes Agent's loop guard (<see cref="ToolLoopGuard"/>) watches
/// every call: it appends guidance to the result of a call that looks like a loop, replaces a repeated
/// result with a reference, and, with hard stops on, refuses a call or ends the turn with a fixed reply. A
/// turn with a step limit (<see cref="AgentTurn.Steps"/>) ends as OpenCode's agents do: its last request keeps
/// its tools, is sent with tools disabled and carries the maximum-steps note, and its text is the reply. A
/// step that stops at its token limit is continued twice at most, and so is one the window cut off, once room is made; when
/// none can be, the reply ends where it stands and says so. A result cut to its limit ends with a
/// marker naming the result's path under <see cref="FileTools.ResultsPath"/>, which <c>read</c> reads on in: the
/// loop holds the turn's results whole and answers that mount itself, beside the host's own mounts
/// (<see cref="AgentTurn.Files"/>).
///
/// Each request is fitted to its slot's window before it is sent (<see cref="ContextFitter"/>): before
/// the turn's first request and before every round after a tool round, old tool outputs are cleared
/// and, if that is not enough, the replayed history is folded into a checkpoint. A request the backend
/// refuses as too large is reduced the same way and sent once more before the turn fails.
///
/// Persistence: a turn that calls tools writes its steps as they complete: its head (prompt and attachments)
/// before the first round, each model response with its calls when it arrives (<see cref="TurnStep"/>), and each
/// result when its round has answered (<see cref="TurnResult"/>), all under one key. When the turn ends, one
/// rich <see cref="ConversationTurnRecord"/> with that key is appended to the canonical
/// <see cref="IConversationStore"/> — the user prompt, the model's thinking, the final reply, token usage and
/// outcome — and the store reads the steps back as its tool trajectory, so a result is stored once. A turn
/// that calls no tool writes only that record. A turn the host abandoned after it wrote steps writes no end and
/// stays unfinished; the next turn of the conversation either resumes it (<see cref="AgentTurn.Resume"/>: no call
/// that has a result runs again, and a call with none is reported to the model as cut off) or ends it as
/// interrupted. That single append-only log is BOTH
/// the model's continuity memory and the durable record mined for self-improvement. The model only
/// replays a projection of it (<see cref="IConversationStore.GetModelContextAsync"/>): the prompt, the tool
/// calls with the results the model read, and the final reply of prior turns, after the latest
/// checkpoint summary (<see cref="Conversation.ModelContextProjection"/>).
///
/// Hooks run at fixed points (<see cref="ITurnHook"/>): before a call, after it, and when the model stops calling
/// tools, before the turn may end. There a todo list with items unfinished (<see cref="TodoHook"/>) comes first, then the
/// host's hooks (<see cref="AgentTurn.Hooks"/>). One that sends the turn on has its note read as a user message; the reply
/// it stopped on stays the start of the turn's reply, a paragraph before what the model writes next, and is the whole reply
/// should the turn reach its step limit. One that takes the reply back has it written again. A hook that breaks stops the turn.
/// </summary>
public class LlmAgent : ILlmAgent
{
    private readonly IBackendScheduler _scheduler;
    private readonly IToolDispatcher _dispatcher;
    private readonly IConversationStore _conversationStore;
    private readonly ContextFitter _fitter;
    private readonly TokenCalibration _calibration;
    private readonly ILlmTokenCounter _counter;
    private readonly ILlmImageInput _images;
    private readonly PictureReading _pictures;
    private readonly LlmAgentOptions _options;
    private readonly string _cutCallNote;
    private readonly ILogger<LlmAgent> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(string Plugin, string Conversation), AgentRequestView> _working = new();

    public LlmAgent(
        IBackendScheduler scheduler,
        IToolDispatcher dispatcher,
        IConversationStore conversationStore,
        ContextFitter fitter,
        TokenCalibration calibration,
        ILlmTokenCounter counter,
        ILlmImageInput images,
        IOptions<LlmAgentOptions> options,
        IOptions<ConversationOptions> conversation,
        ILogger<LlmAgent> logger,
        PictureReading pictures,
        TimeProvider? clock = null)
    {
        _pictures = pictures;
        _clock = clock ?? TimeProvider.System;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _conversationStore = conversationStore;
        _fitter = fitter;
        _calibration = calibration;
        _counter = counter;
        _images = images;
        _options = options.Value;
        _cutCallNote = conversation.Value.CutCallNote;
        _logger = logger;
    }

    public async Task<Result<AgentRunResult>> RunAsync(AgentTurn turn, CancellationToken cancellationToken = default)
    {
        await foreach (var agentEvent in RunStreamAsync(turn, cancellationToken))
        {
            switch (agentEvent.Kind)
            {
                case AgentEventKind.Final:
                    return Result.Success(new AgentRunResult(agentEvent.Text!, agentEvent.Usage, agentEvent.TurnId));
                case AgentEventKind.Error:
                    return Result.Failure<AgentRunResult>(agentEvent.ErrorMessage!);
            }
        }

        // The stream ends with a Final or an Error; an enumeration that stops short of both has nothing
        // to hand back.
        return Result.Failure<AgentRunResult>("The turn ended without a reply.");
    }

    public async IAsyncEnumerable<AgentEvent> RunStreamAsync(
        AgentTurn turn,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var startedAt = turn.Resume?.Entry.Turn?.StartedAt ?? _clock.GetUtcNow();
        var trajectory = new List<RecordedToolCall>();
        var log = new TurnLog(_conversationStore, turn, startedAt, turn.Resume?.TurnKey, _logger, _clock);
        var iterationsRun = 0;
        // The model's reasoning across the whole turn (every round), for the record. What the model reads of it is
        // each tool round's own reasoning, on that round's message in the working request, for this turn only.
        var thinking = new StringBuilder();
        // The reply text handed to the caller since the turn began or since its last text reset. A turn
        // that is stopped is recorded with THIS rather than with nothing: the text was generated, it was
        // shown, and a record that omits it makes the surfaces reading that record disagree with the one
        // that watched it arrive.
        var streamed = new StringBuilder();
        // The reply text of steps that stopped at their token limit and were continued: the reply is that
        // text and the text of the step that finished.
        var continued = new StringBuilder();
        var lengthStops = 0;
        // Set when the window filled while the model wrote: the next request has to be smaller, whatever the estimate says.
        var windowFull = false;
        // A terminal record was emitted (Ok/Error/CapHit). The finally then captures only the case
        // we can't reach in-body: cancellation / an exception unwinding the iterator before a finish.
        var recorded = false;
        var emptyAsks = 0;
        var budgetWarned = false;
        var freeRounds = 0;
        // Set by a round holding a result that closes the turn: the next request is sent with tools disabled.
        var closeNext = false;
        // Which limit the turn has met: the guard's, once it closed a round, until a later round of calls goes unclosed.
        string? metLimit = null;
        // A summary that could not be written is not tried again by the next round of this turn; an
        // overflow still tries it.
        var summaryFailed = false;
        // The turn's hooks: the todo gate, then the host's.
        var hooks = new HookRunner(
            turn.TodoGate ? [new TodoHook(_options.TodoStopNote, _options.TodoStopNudges, turn.ReportsToCome), .. turn.Hooks] : turn.Hooks, _clock, _logger);
        log.Hooks = hooks;
        // The replies the model stopped on when a hook sent it on. They stay the start of the reply, as Hermes keeps
        // each as a message the person sees, and what the model writes after follows them.
        var gated = new StringBuilder();
        // How many calls the turn had made when the todo gate last sent it on; null when it did not, or when the model has
        // since been given something else to answer.
        int? listSentOnAt = null;
        // Where the step budget was last reset: a delivery of steered messages resets it once, as OpenCode's does.
        var budgetStart = 0;
        // The backend's latest count of the request, which the working request is published with.
        LlmUsage? measured = null;

        // A turn begins on a conversation whose earlier unfinished turns have ended.
        await log.EndOthersAsync();

        var tools = turn.Tools;
        // The conversation's todo list and the call that wrote it, when the turn may write one.
        var todos = tools.Any(t => t.Name == TodoWriteTool.Name)
            ? TodoWriteTool.Latest(await _conversationStore.GetHistoryAsync(turn.Plugin, turn.ConversationId, cancellationToken))
            : null;

        var (working, turnStart, sentReminder) = await OpeningAsync(turn, todos, cancellationToken);
        log.Reminder = sentReminder;
        // Every result of the turn, whole, in the order they came, for read to page through under /conversation/results.
        var held = new OrderedDictionary<string, HeldResult>(StringComparer.Ordinal);
        var results = ResultsMount(turn, held);
        if (turn.Resume is { } resumed)
        {
            await ResumeAsync(turn, resumed, log, working, trajectory, held, cancellationToken);
            log.Resumes.Add(new TurnResume(trajectory.Count, _clock.GetUtcNow()));
        }
        // The replay leaves out what was cleared before, so the record alone does not say what the model still reads.
        if (working.Any(m => m.Cleared))
            turn.RoomMade?.Invoke(working);
        // Monotonic across the whole turn (every round), so a call the backend gave no id gets a unique,
        // stable one that pairs its tool.start with its tool.result.
        var toolCallSeq = 0;
        var usedCallIds = new HashSet<string>(StringComparer.Ordinal);
        var loopOptions = _options.LoopGuard;
        if (turn.HardStop is { } hardStop && hardStop != loopOptions.HardStop)
            loopOptions = new ToolLoopOptions
            {
                WarningsEnabled = loopOptions.WarningsEnabled,
                HardStop = hardStop,
                ExactFailureWarnAfter = loopOptions.ExactFailureWarnAfter,
                ExactFailureBlockAfter = loopOptions.ExactFailureBlockAfter,
                SameToolFailureWarnAfter = loopOptions.SameToolFailureWarnAfter,
                SameToolFailureHaltAfter = loopOptions.SameToolFailureHaltAfter,
                NoProgressWarnAfter = loopOptions.NoProgressWarnAfter,
                NoProgressBlockAfter = loopOptions.NoProgressBlockAfter,
            };
        var guard = new ToolLoopGuard(
            loopOptions,
            name => ToolTraits.Of(tools.FirstOrDefault(t => t.Name == name) ?? turn.Bridge?.Tools.FirstOrDefault(t => t.Name == name)),
            turn.HardStopWhen);
        // A call is named tc_N, N counting on from the calls the conversation already replays, so one id names
        // one call in what the model reads.
        foreach (var message in working)
        {
            foreach (var replayedCall in message.ToolCalls ?? [])
                if (replayedCall.Id is { } replayedId && usedCallIds.Add(replayedId))
                    toolCallSeq = Math.Max(toolCallSeq, MintedSequence(replayedId) + 1);
        }

        try
        {
            if (log.Resumes.Count > 0)
                yield return AgentEvent.Resumed(log.Resumes[^1].After);

            // With a step limit, the requests before the last may call tools; the last is the closing step
            // below. Without one, the turn runs until the model answers or the loop guard ends it.
            for (var iteration = turn.Resume?.Rounds.Count(r => r.Steer is null) ?? 0;
                 turn.Steps is not { } stepLimit || iteration - budgetStart < stepLimit - 1;
                 iteration++)
            {
                iterationsRun = iteration + 1;

                // What the person sent while the last round ran stands right after its results, before the next request.
                var delivered = await TakeSteersAsync(turn, closing: false, log, working, trajectory, thinking, cancellationToken);
                foreach (var steer in delivered)
                    yield return AgentEvent.Steered(steer);
                if (delivered.Count > 0)
                {
                    listSentOnAt = null;
                    budgetStart = iteration;
                    budgetWarned = false;
                }

                // Checked before the turn's first request and again before each round that follows a
                // tool round, so a turn that gathers a lot is fitted as it grows.
                var fitted = new FitResult();
                await foreach (var fitEvent in FitAsync(
                    turn, log, working, tools, turnStart, overflowed: windowFull, allowSummary: !summaryFailed, fitted, guard, cancellationToken))
                    yield return fitEvent;
                var fit = fitted.Fit;
                // A reply the full window cut off goes on only in a request that leaves it room.
                var endsHere = windowFull && !fit.Answerable;
                windowFull = false;
                turnStart = fit.TurnStart;
                summaryFailed |= fit.SummaryFailed;
                // A summary that folded the call that wrote the todo list leaves the model the list itself.
                if (TodoSnapshotDue(working, todos) is { } snapshot)
                    working.Add(LlmMessage.User(snapshot));
                Publish(turn, working, tools, turnStart, measured);

                // An overflow is answered once per request: the context is reduced as far as it will
                // go and the same request goes again.
                var overflowRetried = false;
                // The turn's opening calls stand where the first model response would: its first round is
                // theirs, and the model is first asked after their results.
                var opening = iteration == 0 && turn.OpeningCalls.Count > 0;
                var step = new StepState { ToolCalls = opening ? [.. turn.OpeningCalls] : null };
                while (!opening && !endsHere)
                {
                    step = new StepState();
                    var requestChars = TokenCalibration.Characters(working, tools);
                    var imageTokens = TokenCalibration.Images(working) * _images.Current.TokensPerImage;
                    var sent = working.ToList();
                    await foreach (var streamEvent in StreamStepAsync(
                        working, tools, turn, step, streamed, thinking, toolChoice: closeNext ? "none" : null, turnStart, cancellationToken,
                        OnlyMarkedSince(listSentOnAt, trajectory, todos?.Todos) ? SilenceAfterTheList : null))
                        yield return streamEvent;

                    await CalibrateAsync(turn, sent, tools, requestChars, imageTokens, step, cancellationToken);
                    if (step.Overflow is null || overflowRetried)
                        break;

                    overflowRetried = true;
                    _logger.LogWarning(
                        "The backend refused a request of conversation {Conversation} as too large; compacting and retrying once",
                        turn.ConversationId);
                    var refitted = new FitResult();
                    await foreach (var fitEvent in FitAsync(
                        turn, log, working, tools, turnStart, overflowed: true, allowSummary: true, refitted, guard, cancellationToken))
                        yield return fitEvent;
                    var refit = refitted.Fit;
                    turnStart = refit.TurnStart;
                    if (!refit.Changed)
                        break;
                }

                var content = step.Content;
                var toolCalls = step.ToolCalls;
                var error = step.Error;
                var usage = step.Usage;
                measured = usage ?? measured;

                if (usage is not null)
                    yield return AgentEvent.StepEnded(usage);

                // The window is full and there is nothing left to make room with, or room was made as often as a reply is
                // continued: what the person has read of the reply stands, and they are told that it ends here.
                if (endsHere || step.Overflow is not null && continued.Length > 0
                    || step.FinishReason == FinishReasons.Window && lengthStops >= _options.OutputLimitContinuations)
                {
                    _logger.LogWarning(
                        "The window is full and the reply of conversation {Conversation} ends where it stands", turn.ConversationId);
                    var ending = "\n\n" + _options.WindowFullNote;
                    var cutOff = (gated.ToString() + continued + content).Trim() + ending;
                    streamed.Append(ending);
                    yield return AgentEvent.Token(ending);
                    var cutOffId = await PersistTurnAsync(
                        turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.CapHit, cutOff, usage, null, thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.Final(cutOff, usage, cutOffId, TurnOutcome.CapHit, steps: iterationsRun);
                    yield break;
                }

                if (step.Overflow is not null
                    && await _fitter.MessageTooLongAsync(FitRequest(turn, working, tools, turnStart), cancellationToken))
                    error = ContextExceededException.MessageTooLong;

                if (error is not null)
                {
                    await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Error, null, null, error, thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.Error(error);
                    yield break;
                }

                if (toolCalls is { Count: > 0 })
                {
                    lengthStops = 0;
                    // A tool round emits no user-facing prose; intermediate content is NOT replayed.
                    // Surface per-tool events: all tool.start (input order) BEFORE dispatch, then all
                    // tool.result (input order) after — a deterministic, batched order that matches the
                    // model-feedback append order below.
                    // Each call is named once, up front, so the matching tool.start/tool.result (emitted
                    // in separate loops, same index order) carry the SAME id, and so does the dispatcher.
                    // Each is then repaired against the offered tools: the call the model sees, the
                    // events carry and the dispatcher receives is the repaired one.
                    var prepared = new List<PreparedCall>(toolCalls.Count);
                    // The calls refused for their input: the guard counts them as it counts a failure, so the same
                    // invalid call made round after round reaches the guard's bound and closes the turn.
                    var invalid = new List<bool>(toolCalls.Count);
                    var closedByGuard = false;
                    foreach (var call in toolCalls)
                    {
                        // A call the model made is named by the harness: the model copies a call's id into the
                        // path of its result, and a short id is one it copies right. A turn's opening calls keep the
                        // ids they were recorded under.
                        var id = opening && !string.IsNullOrEmpty(call.Id) && usedCallIds.Add(call.Id)
                            ? call.Id
                            : MintCallId(ref toolCallSeq, usedCallIds);
                        var candidate = ToolCallRepair.Prepare(call with { Id = id }, tools, turn.Bridge);
                        var refusedInput = candidate.Refusal is not null;
                        // The guard may refuse a call it has seen fail or answer the same too often.
                        if (guard.BeforeCall(candidate.Call) is { Refuses: true } blocked)
                        {
                            candidate = candidate with { Refusal = blocked.Message };
                            closedByGuard |= blocked.Action == LoopAction.Close;
                            refusedInput = false;
                        }
                        prepared.Add(candidate);
                        invalid.Add(refusedInput);
                    }

                    var calls = prepared.Select(p => p.Call).ToList();
                    // What the model reads back is the call it wrote: a call through the bridge stands as the bridge call.
                    var sent = prepared.Select(p => (p.Sent ?? p.Call) with { Id = p.Call.Id }).ToList();
                    // The round's reasoning rides on its message for the rest of the turn, and the dialect decides
                    // whether the backend sends it. The store keeps reasoning for the record only, so a later turn
                    // replays the round without it.
                    working.Add(LlmMessage.AssistantToolCalls(sent) with
                    {
                        Reasoning = step.Reasoning.Length == 0 ? null : step.Reasoning.ToString(),
                    });
                    await log.StepAsync(sent, thinking);
                    // What a surface shows of each call: its title, filled from the arguments, and its class.
                    var titles = prepared.Select(p => ToolTitle.Fill(p.Tool?.Title, p.Call.Arguments)).ToList();
                    // A call the turn holds is announced and run once its hold is released; the round's other calls go meanwhile.
                    var holds = prepared.Select(p => p.Refusal is null ? turn.Holds?.Invoke(p.Call.Name.Name) : null)
                        .Select(h => h is { IsCompleted: false } ? h : null).ToList();
                    var now = Enumerable.Range(0, calls.Count).Where(i => holds[i] is null).ToList();
                    foreach (var i in now)
                        yield return AgentEvent.ToolStart(calls[i].Name, calls[i].Arguments, calls[i].Id, titles[i], prepared[i].Tool?.Kind);

                    var dispatching = turn.Dispatcher ?? _dispatcher;
                    var started = DispatchRoundAsync([.. now.Select(i => prepared[i])], turn, hooks, iteration, dispatching, results, cancellationToken);
                    var outputs = new ToolExecution[calls.Count];
                    var released = new List<int>();
                    Task<ToolExecution[]>? afterwards = null;
                    foreach (var i in Enumerable.Range(0, calls.Count).Where(i => holds[i] is not null))
                    {
                        await holds[i]!.WaitAsync(cancellationToken);
                        released.Add(i);
                        yield return AgentEvent.ToolStart(calls[i].Name, calls[i].Arguments, calls[i].Id, titles[i], prepared[i].Tool?.Kind);
                    }

                    if (released.Count > 0)
                        afterwards = DispatchRoundAsync([.. released.Select(i => prepared[i])], turn, hooks, iteration, dispatching, results, cancellationToken);

                    var ranNow = await started;
                    for (var k = 0; k < now.Count; k++)
                        outputs[now[k]] = ranNow[k];
                    if (afterwards is not null)
                    {
                        var ranLater = await afterwards;
                        for (var k = 0; k < released.Count; k++)
                            outputs[released[k]] = ranLater[k];
                    }

                    // Hermes's checkpoint: once per turn, at the configured share of the step limit, on the
                    // round's newest result.
                    var warnBudget = !budgetWarned && turn.Steps is { } steps && turn.BudgetWarningRatio is { } ratio
                        && iterationsRun - budgetStart >= Math.Ceiling(ratio * steps);
                    for (int i = 0; i < calls.Count; i++)
                    {
                        var limit = prepared[i].Tool?.ResultLimit ?? _options.MaxToolOutputChars;
                        var id = calls[i].Id!;
                        var output = outputs[i].Output;
                        var read = ToolResultText.Truncate(output, limit, id, ToolResultText.Reads(turn.Tools));
                        held[id] = new HeldResult(output, calls[i].Name.Name);
                        if (calls[i].Name.Name == TodoWriteTool.Name && !outputs[i].IsError
                            && TodoWriteTool.Read(calls[i].Arguments) is { } written)
                            todos = (written, id);

                        // A call the guard refused is reported as failed and judged no further, and so is one the
                        // person said no to: their answer is not a failure of the tool, and the guard's advice to keep
                        // using tools would work against it. A call a rule refused is no failure either, and only the
                        // same call made again counts. A call refused for its input is a failure the guard counts.
                        var failed = outputs[i].IsError;
                        if ((prepared[i].Refusal is null || invalid[i]) && outputs[i].Permission?.Reply != ToolPermission.Rejected && !outputs[i].Closes)
                        {
                            var compared = ToolLoopGuard.Compared(output, outputs[i].Images);
                            var decision = outputs[i].Refused
                                ? guard.AfterRefusal(calls[i])
                                : guard.AfterCall(calls[i], compared, failed);
                            var observed = guard.ObserveCall(calls[i], compared, failed);
                            // One note at most: the streak's or the cycle's notice, which names the repeat, or else the
                            // decision's guidance.
                            read = (observed.Stub ?? read)
                                   + (observed.Notice is { } notice ? "\n\n" + notice : ToolLoopGuard.Guidance(decision));
                        }

                        if (warnBudget && i == calls.Count - 1)
                        {
                            budgetWarned = true;
                            read += "\n\n" + _options.BudgetWarningNote
                                .Replace("{used}", (iterationsRun - budgetStart).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                                .Replace("{maximum}", turn.Steps!.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                        }

                        // A call a hook stopped has nothing for the hooks to look at.
                        if (prepared[i].Refusal is null && !outputs[i].Stopped && !outputs[i].Interrupts && hooks.Fault is null
                            && await hooks.AfterCallAsync(new HookCall(calls[i], prepared[i].Tool), new HookResult(output, outputs[i].IsError), cancellationToken) is { } noted)
                            read += "\n\n" + noted;

                        // After every cut and note, so the instructions are read whole.
                        if (outputs[i].Skill is { } loaded)
                            read += "\n\n" + loaded.Text;

                        working.Add(LlmMessage.Tool(sent[i].Name, read, calls[i].Id).EndingWith(outputs[i].Skill, outputs[i].IsError));
                        // The model only sees the string Output (above); the structured Data card is NOT
                        // replayed to the model, but IS persisted in the trajectory so a surface can
                        // re-scaffold the §5·a tool.result (summary + card) from history.
                        trajectory.Add(new RecordedToolCall(
                            calls[i].Name, calls[i].Arguments, outputs[i].Output, outputs[i].DurationMs, outputs[i].Data,
                            outputs[i].IsError, outputs[i].Pending, titles[i], prepared[i].Tool?.Kind, outputs[i].Outcome,
                            outputs[i].Question, id, read == output ? null : read, limit, outputs[i].Permission, iteration,
                            prepared[i].Sent?.Arguments) { Skill = outputs[i].Skill, Refused = outputs[i].Refused });
                        await log.ResultAsync(trajectory[^1]);
                        // Data also rides the live event untouched to the streaming surface.
                        yield return AgentEvent.ToolResult(
                            calls[i].Name, outputs[i].Output, calls[i].Id, outputs[i].Data, outputs[i].IsError,
                            outputs[i].DurationMs, outputs[i].Pending, outputs[i].Outcome, calls[i].Arguments,
                            outputs[i].Permission?.Reply == ToolPermission.Here) with { StoppedBy = outputs[i].StoppedBy, ToolRefused = outputs[i].Refused };
                    }

                    // A call that got no answer on a profile that interrupts (ToolOutput.Interrupts) ends the turn: the model
                    // does not go on without it, and the turn is ended as interrupted with what it wrote.
                    if (outputs.Any(o => o.Interrupts))
                    {
                        var stopped = streamed.ToString().Trim();
                        await PersistTurnAsync(
                            turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Interrupted,
                            stopped.Length == 0 ? null : stopped, usage, null, thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.Interrupted("A tool did not answer, so the turn was interrupted.");
                        yield break;
                    }

                    // A hook that broke ends the turn after the round: its calls that ran keep their results, and the model
                    // is asked nothing more until the hook is mended.
                    if (hooks.Fault is { } broken)
                    {
                        var stopped = streamed.ToString().Trim();
                        await PersistTurnAsync(
                            turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Interrupted,
                            stopped.Length == 0 ? null : stopped, usage, HookText.Broken(broken), thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.HookBroke(broken);
                        yield break;
                    }

                    // Pictures a tool hands the model stand in one message after the round's results.
                    var shown = outputs.Where(o => o.Images is { Count: > 0 }).SelectMany(o => o.Images!).ToList();
                    if (shown.Count > 0)
                        working.Add(await _pictures.InWordsAsync(LlmMessage.User(ToolImagesNote, shown) with { FromTool = true }, cancellationToken));
                    Publish(turn, working, tools, turnStart, measured);

                    closeNext = closedByGuard || outputs.Any(o => o.Closes);
                    metLimit = closedByGuard ? TurnLimits.LoopGuard : null;

                    // A round of nothing but repeats the tools did nothing for spends no step, a few times a turn.
                    if (turn.Steps is not null && outputs.All(o => o.Repeat) && freeRounds < MaxFreeRounds)
                    {
                        freeRounds++;
                        iteration--;
                    }

                    // A round whose every result says the turn is over, or one that holds a result that
                    // hands the turn to the person, ends it here: the tools' results
                    // are the answer, and the reply is whatever was written beside them.
                    if (outputs.All(o => o.Terminate) || outputs.Any(o => o.EndsTurn))
                    {
                        var closed = streamed.ToString().Trim();
                        var closedTurnId = await PersistTurnAsync(
                            turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Ok,
                            closed.Length == 0 ? null : closed, usage, null, thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.Final(closed, usage, closedTurnId);
                        yield break;
                    }

                    // The guard ended the turn: the person reads why, and no further request is made.
                    if (guard.Halt is { } halt)
                    {
                        _logger.LogWarning(
                            "The loop guard stopped {Tool} ({Code}, {Count}) for conversation {Conversation}",
                            halt.Tool, halt.Code, halt.Count, turn.ConversationId);
                        var haltReply = ToolLoopGuard.HaltReply(halt);
                        streamed.Append(haltReply);
                        yield return AgentEvent.Token(haltReply);
                        var haltTurnId = await PersistTurnAsync(
                            turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.CapHit, haltReply, usage, null, thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.Final(haltReply, usage, haltTurnId, TurnOutcome.CapHit, TurnLimits.LoopGuard);
                        yield break;
                    }

                    continue;
                }

                // A step that stopped at its token limit, or because the window was full, is continued: what it wrote stands,
                // and the model is told to go on in smaller pieces. Past the allowed continuations the turn fails.
                if (step.FinishReason is FinishReasons.Length or FinishReasons.Window)
                {
                    windowFull = step.FinishReason == FinishReasons.Window;
                    lengthStops++;
                    if (lengthStops > _options.OutputLimitContinuations)
                    {
                        var truncated = $"Response still truncated after {_options.OutputLimitContinuations} output token limit continuations";
                        await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Error,
                            streamed.Length == 0 ? null : streamed.ToString(), usage, truncated, thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.Error(truncated);
                        yield break;
                    }

                    _logger.LogWarning(
                        "A step of conversation {Conversation} stopped at its token limit; continuing ({Count} of {Max})",
                        turn.ConversationId, lengthStops, _options.OutputLimitContinuations);
                    listSentOnAt = null;
                    continued.Append(content);
                    if (content.Length > 0)
                        working.Add(LlmMessage.Assistant(content.ToString()));
                    working.Add(LlmMessage.User(_options.OutputLimitNote));
                    continue;
                }

                lengthStops = 0;

                // Final turn: review it, then persist the whole turn (the canonical record) and signal
                // completion.
                var text = (gated.ToString() + continued + content).Trim();

                // Nothing written right after tool results is a model that lost the thread between reading
                // and answering, and the results it needs are already in front of it: one more round is
                // asked for, with its tools, in case a call is still missing. Nothing written again, after
                // that round or after the calls it made, is asked for once more with tools disabled, so the
                // turn ends on an answer from the results rather than on another call. An empty reply to the
                // person's own message has nothing new to answer from.
                if (text.Length == 0 && working.Count > 0
                    && (emptyAsks == 0 && working[^1].Role == LlmRole.Tool || emptyAsks == 1 && trajectory.Count > 0))
                {
                    emptyAsks++;
                    closeNext = emptyAsks == MaxEmptyAsks;
                    _logger.LogWarning(
                        "Model wrote nothing after its tool results; asking once more{Closed} for conversation {Conversation}",
                        closeNext ? " with tools disabled" : "", turn.ConversationId);
                    working.Add(LlmMessage.User(_options.EmptyAfterToolsNote));
                    continue;
                }

                // The hooks see the reply before the turn may end on it.
                var verdict = await hooks.BeforeEndAsync(new HookReply { Text = text, Calls = trajectory, Todos = todos?.Todos }, cancellationToken);
                if (verdict.Amendment is { } amendment)
                {
                    // The reply is already on the consumer's screen token by token, so the amendment is
                    // streamed too — a client that renders the live tokens and never re-reads the final
                    // text still sees it.
                    text += amendment;
                    streamed.Append(amendment);
                    yield return AgentEvent.Token(amendment);
                }

                if (hooks.Fault is { } endFault)
                {
                    await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Interrupted,
                        text.Length == 0 ? null : text, usage, HookText.Broken(endFault), thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.HookBroke(endFault);
                    yield break;
                }

                if (verdict.SendBack is { TakesBack: false } goesOn)
                {
                    _logger.LogInformation(
                        "Conversation {Conversation} was sent on by the hook {Hook}: {Count} item(s) open",
                        turn.ConversationId, verdict.Run!.Hook, goesOn.Open.Count);
                    gated.Clear().Append(text).Append(GatedBreak);
                    listSentOnAt = verdict.Run!.Hook == TurnGates.Todo ? trajectory.Count : null;
                    continued.Clear();
                    streamed.Append(GatedBreak);
                    yield return AgentEvent.Token(GatedBreak);
                    log.Gates.Add(new TurnGate(verdict.Run!.Hook, goesOn.Open, trajectory.Count, _clock.GetUtcNow()));
                    yield return AgentEvent.Gated(verdict.Run!.Hook, goesOn.Open);
                    working.Add(LlmMessage.Assistant(content.ToString().Trim()));
                    working.Add(LlmMessage.User(goesOn.Note!));
                    continue;
                }

                if (verdict.SendBack is { } again)
                {
                    _logger.LogWarning(
                        "Reply taken back by the hook {Hook}; re-prompting for conversation {Conversation}", verdict.Run!.Hook, turn.ConversationId);
                    // The rejected attempt is taken back: a surface that honours the reset clears it now,
                    // and the final text and the record hold only what the next attempt writes, so a
                    // claim a hook found false is never the answer a person is left with.
                    streamed.Clear();
                    continued.Clear();
                    gated.Clear();
                    listSentOnAt = null;
                    yield return AgentEvent.TextReset(verdict.Run);
                    working.Add(LlmMessage.Assistant(content.ToString().Trim()));
                    working.Add(LlmMessage.User(again.Note!));
                    continue;
                }

                // A turn that ran to completion and wrote nothing is not a success. Handing an empty
                // string to a surface is indistinguishable from being ignored, so it is recorded as
                // Empty and answered with something a person can hear. The canned reply is streamed as
                // a token as well as carried in the Final, because no token has been emitted at all
                // here and a client that renders the live stream and never re-reads the final text
                // would otherwise show an empty answer.
                // A turn that changed something says so rather than asking to be asked again, which would make
                // the change twice: what was done is in the calls a surface shows above the reply.
                if (string.IsNullOrWhiteSpace(text))
                {
                    _logger.LogWarning(
                        "Model produced an empty reply for conversation {Conversation} after {Iterations} iteration(s)",
                        turn.ConversationId, iterationsRun);
                    var emptyReply = !trajectory.Any(MadeChange) ? _options.EmptyReplyReply
                        : DoneIn(trajectory) is { } done ? _options.EmptyAfterToldChangeReply.Replace("{done}", done, StringComparison.Ordinal)
                        : _options.EmptyAfterChangeReply;
                    var emptyTurnId = await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Empty, emptyReply, usage, null, thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.Token(emptyReply);
                    yield return AgentEvent.Final(emptyReply, usage, emptyTurnId, TurnOutcome.Empty, metLimit);
                    yield break;
                }

                // A message the person sent while the reply was written goes on in the same turn, as OpenCode's loop takes
                // the next input: the reply stands as the start of the turn's reply, as a stop gate's does, and the model
                // answers the message after it. With nothing pending the turn closes to input and ends.
                var late = await TakeSteersAsync(turn, closing: true, log, working, trajectory, thinking, cancellationToken,
                    before: LlmMessage.Assistant(content.ToString().Trim()), replyAt: text.Length);
                if (late.Count > 0)
                {
                    gated.Clear().Append(text).Append(GatedBreak);
                    listSentOnAt = null;
                    continued.Clear();
                    streamed.Append(GatedBreak);
                    yield return AgentEvent.Token(GatedBreak);
                    foreach (var steer in late)
                        yield return AgentEvent.Steered(steer);
                    budgetStart = iteration + 1;
                    budgetWarned = false;
                    continue;
                }

                // Usage of the producing (final) call — the turn's context occupancy.
                var turnId = await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Ok, text, usage, null, thinking.ToString());
                recorded = true;
                // A conversation near its budget has its next summary written while it is idle.
                if (!turn.Ephemeral)
                    _ = _fitter.PrepareAheadAsync(turn.Plugin, turn.ConversationId, turn.PromptFamily ?? IBackendScheduler.DefaultFamily, usage);
                yield return AgentEvent.Final(text, usage, turnId, limit: metLimit);
                yield break;
            }

            // The step limit is reached after a gate sent the turn back: the reply the model stopped on stands,
            // as Hermes keeps it, rather than another request.
            if (gated.ToString().Trim() is { Length: > 0 } kept)
            {
                var keptTurnId = await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.CapHit, kept, null, null, thinking.ToString());
                recorded = true;
                yield return AgentEvent.Final(kept, null, keptTurnId, TurnOutcome.CapHit, TurnLimits.Steps, iterationsRun);
                yield break;
            }

            // The step limit is reached. OpenCode's last step: the request keeps its tools, so the backend
            // reuses the prefix it computed, and is sent with tools disabled and the maximum-steps note.
            iterationsRun++;
            _logger.LogWarning(
                "Conversation {Conversation} reached its {Max}-step limit; closing with tools disabled",
                turn.ConversationId, turn.Steps);
            working.Add(LlmMessage.User(_options.MaxStepsNote));
            await foreach (var fitEvent in FitAsync(
                turn, log, working, tools, turnStart, overflowed: false,
                allowSummary: !summaryFailed, new FitResult(), guard, cancellationToken))
                yield return fitEvent;
            var closing = new StepState();
            await foreach (var streamEvent in StreamStepAsync(
                working, tools, turn, closing, streamed, thinking, toolChoice: "none", turnStart, cancellationToken))
                yield return streamEvent;

            if (closing.Usage is not null)
                yield return AgentEvent.StepEnded(closing.Usage);

            if (closing.Error is not null)
                _logger.LogWarning(
                    "The closing step at the step limit failed for conversation {Conversation}: {Error}",
                    turn.ConversationId, closing.Error);

            var cappedText = (continued.ToString() + closing.Content).Trim();
            if (cappedText.Length > 0)
            {
                var closingVerdict = await hooks.BeforeEndAsync(
                    new HookReply { Text = cappedText, Calls = trajectory, Todos = todos?.Todos, Closing = true }, cancellationToken);
                if (closingVerdict.Amendment is { } last)
                {
                    cappedText += last;
                    streamed.Append(last);
                    yield return AgentEvent.Token(last);
                }

                if (hooks.Fault is { } closingFault)
                {
                    await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.Interrupted,
                        cappedText, closing.Usage, HookText.Broken(closingFault), thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.HookBroke(closingFault);
                    yield break;
                }
            }
            else
            {
                // Nothing came of the closing step either. No token has reached a surface for it, so
                // the canned reply is streamed as well as carried in the Final.
                cappedText = _options.MaxStepsReply;
                yield return AgentEvent.Token(cappedText);
            }

            var cappedTurnId = await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun, TurnOutcome.CapHit, cappedText, closing.Usage, null, thinking.ToString());
            recorded = true;
            yield return AgentEvent.Final(cappedText, closing.Usage, cappedTurnId, TurnOutcome.CapHit, TurnLimits.Steps, iterationsRun);
        }
        finally
        {
            Withdraw(turn);
            // Reached on normal completion (recorded already true → skip) AND on any exception
            // unwinding the iterator before a terminal record — including a consumer that stops
            // enumerating after Ctrl-C (disposal runs this finally). A genuine cancellation has the
            // token requested by now → Cancelled; an unexpected throw (e.g. a dispatcher that doesn't
            // swallow) records Error instead of masquerading as a user bail-out.
            //
            // The record carries whatever reply text was streamed before it ended. A surface that
            // watched the turn and one that reads it back afterwards must describe it the same way,
            // and a stopped turn holding nothing would make them describe two different things.
            if (!recorded && log.Opened && cancellationToken.IsCancellationRequested && turn.Abandoned?.Invoke() == true)
            {
                // The host is stopping and the turn wrote steps: it stays unfinished, so the conversation
                // can go on from them wherever it is continued.
                _logger.LogInformation(
                    "Conversation {Conversation} abandoned its turn after {Rounds} step(s); the turn stays unfinished",
                    turn.ConversationId, iterationsRun);
            }
            else if (!recorded)
            {
                await PersistTurnAsync(turn, log, startedAt, trajectory, iterationsRun,
                    cancellationToken.IsCancellationRequested ? TurnOutcome.Cancelled : TurnOutcome.Error,
                    streamed.Length == 0 ? null : streamed.ToString(), null, null, thinking.ToString());
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="working"/> as it stands the conversation's working request, which
    /// <see cref="Working"/> answers while the turn runs. A copy: the loop goes on rewriting its own list.
    /// </summary>
    private void Publish(
        AgentTurn turn, List<LlmMessage> working, IReadOnlyList<LlmToolDefinition> tools, int turnStart, LlmUsage? usage)
    {
        if (!turn.Ephemeral)
            _working[(turn.Plugin, turn.ConversationId)] = new AgentRequestView([.. working], tools, turnStart, usage, turn.Think);
    }

    private void Withdraw(AgentTurn turn)
    {
        if (!turn.Ephemeral)
            _working.TryRemove((turn.Plugin, turn.ConversationId), out _);
    }

    public AgentRequestView? Working(string plugin, string conversationId) =>
        _working.TryGetValue((plugin, conversationId), out var view) ? view : null;

    public async Task<AgentRequestView> PreviewAsync(AgentTurn turn, CancellationToken cancellationToken = default)
    {
        var tools = turn.Tools;
        var todos = tools.Any(t => t.Name == TodoWriteTool.Name)
            ? TodoWriteTool.Latest(await _conversationStore.GetHistoryAsync(turn.Plugin, turn.ConversationId, cancellationToken))
            : null;
        var (working, turnStart, _) = await OpeningAsync(turn with { Continuation = true, Reminder = null }, todos, cancellationToken);
        return new AgentRequestView(working, tools, turnStart, null, turn.Think);
    }

    /// <summary>The N of an id of the form <c>tc_N</c>, or -1 for any other id.</summary>
    private static int MintedSequence(string id) =>
        id.StartsWith("tc_", StringComparison.Ordinal)
        && int.TryParse(id.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;

    /// <summary>
    /// The mount of the conversation's tool results, whole, by call id: the running turn's from <paramref name="held"/>,
    /// then the recorded ones, newest first, the newest of two under one id standing.
    /// </summary>
    private TextMount ResultsMount(AgentTurn turn, OrderedDictionary<string, HeldResult> held) =>
        new(FileTools.ResultsPath, FileTools.ResultsAbout, async cancellationToken =>
        {
            var files = new List<TextFile>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string id, string tool, string text)
            {
                if (seen.Add(id))
                    files.Add(new TextFile(id, text, Encoding.UTF8.GetByteCount(text), tool));
            }

            for (var i = held.Count - 1; i >= 0; i--)
            {
                var (id, result) = held.GetAt(i);
                Add(id, result.Tool, result.Text);
            }

            var history = await _conversationStore.GetHistoryAsync(turn.Plugin, turn.ConversationId, cancellationToken);
            for (var i = history.Count - 1; i >= 0; i--)
            {
                var calls = history[i].Turn?.Tools ?? [];
                for (var j = calls.Count - 1; j >= 0; j--)
                    if (calls[j].CallId is { } id)
                        Add(id, calls[j].Name.Name, calls[j].Summary);
            }

            return files;
        });

    /// <summary>
    /// The next unused call id of the form <c>tc_N</c>, the name of every call the model makes in the turn.
    /// </summary>
    private static string MintCallId(ref int sequence, HashSet<string> used)
    {
        string id;
        do
        {
            id = $"tc_{sequence++}";
        }
        while (!used.Add(id));
        return id;
    }

    /// <summary>What one model generation produced, read off its chunk stream.</summary>
    private sealed class StepState
    {
        public StringBuilder Content { get; } = new();

        /// <summary>The generation's reasoning.</summary>
        public StringBuilder Reasoning { get; } = new();

        public List<LlmToolCall>? ToolCalls { get; set; }
        public string? Error { get; set; }
        public LlmUsage? Usage { get; set; }

        /// <summary>Why the generation stopped, as the backend named it.</summary>
        public string? FinishReason { get; set; }

        /// <summary>Set when the backend refused the request as larger than the slot's window.</summary>
        public ContextExceededException? Overflow { get; set; }
    }

    /// <summary>
    /// Fits the request to the slot's window before it is sent; see <see cref="ContextFitter"/>.
    /// <paramref name="working"/> is rewritten in place.
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> FitAsync(
        AgentTurn turn, TurnLog log, List<LlmMessage> working, IReadOnlyList<LlmToolDefinition> tools, int turnStart,
        bool overflowed, bool allowSummary, FitResult result, ToolLoopGuard guard,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = FitRequest(turn, working, tools, turnStart) with
        {
            Overflowed = overflowed, AllowSummary = allowSummary && !turn.Ephemeral, Keep = !turn.Ephemeral,
        };

        var skills = SkillCalls(working);

        // The summary is a model call a surface would otherwise wait on in silence, so it is announced
        // before it starts.
        var clearing = await _fitter.ClearAsync(request, cancellationToken);
        if (clearing.Cleared > 0)
            yield return AgentEvent.Compacting(CompactionStage.Clearing);

        if (!clearing.NeedsSummary)
        {
            result.Fit = clearing.ToFit(turnStart);
        }
        else
        {
            yield return AgentEvent.Compacting(CompactionStage.Summarizing);
            result.Fit = await _fitter.SummarizeAsync(request, clearing, cancellationToken);
        }

        SayOverBudget(turn, log, working, result.Fit);
        if (!result.Fit.Changed)
            yield break;
        var standing = SkillCalls(working).Select(c => c.Id).ToHashSet();
        foreach (var call in skills.Where(c => !standing.Contains(c.Id)))
            guard.GaveWay(call);
        turn.RoomMade?.Invoke(working);
    }

    private static ContextFitRequest FitRequest(AgentTurn turn, List<LlmMessage> working, IReadOnlyList<LlmToolDefinition> tools, int turnStart) => new()
    {
        Plugin = turn.Plugin,
        ConversationId = turn.ConversationId,
        Family = turn.PromptFamily ?? IBackendScheduler.DefaultFamily,
        Messages = working,
        Tools = tools,
        TurnStart = turnStart,
        AttributeSpeakers = turn.Speaker is not null,
        Think = turn.Think,
    };

    // The calls of the skill tool whose text the messages hold.
    private static List<LlmToolCall> SkillCalls(List<LlmMessage> messages)
    {
        var held = messages.Where(m => m.ToolName == ModelContextProjection.SkillTool && SkillText.In(m)).Select(m => m.ToolCallId).ToHashSet();
        return [.. messages.SelectMany(m => m.ToolCalls ?? []).Where(c => c.Name == ModelContextProjection.SkillTool && held.Contains(c.Id))];
    }

    // Once a turn: a request that nothing left to do brings under its budget, and how much of it is the turn's own, which is
    // never folded.
    private void SayOverBudget(AgentTurn turn, TurnLog log, List<LlmMessage> working, ContextFit fit)
    {
        if (fit.Fits || log.OverBudget || turn.Ephemeral)
            return;

        log.OverBudget = true;
        _logger.LogWarning(
            "A turn of {Conversation} is over its budget with everything cleared and folded: {Tokens} of {Budget} tokens, and {Own} of its {Messages} messages are its own",
            turn.ConversationId, fit.EstimatedTokens, fit.BudgetTokens, working.Count - fit.TurnStart, working.Count);
    }

    /// <summary>Carries the outcome of <see cref="FitAsync"/>, which streams events and cannot return it.</summary>
    private sealed class FitResult
    {
        public ContextFit Fit { get; set; } = null!;
    }

    /// <summary>
    /// Checks what the backend counted for the request just sent against what the counter counts for it as the backend
    /// read it (<see cref="TokenCountBasis.Sent"/>); the figures are the same, and a warning says so when they are not. A backend with no counter teaches the token estimate instead: from the usage a finished step
    /// reports, or the figures an overflow refusal carries, less what the request's images took, since the estimate
    /// counts them apart from the characters.
    /// </summary>
    private async Task CalibrateAsync(
        AgentTurn turn, List<LlmMessage> sent, IReadOnlyList<LlmToolDefinition> tools, int requestChars, int imageTokens,
        StepState step, CancellationToken cancellationToken)
    {
        var tokens = step.Usage?.PromptTokens ?? step.Overflow?.PromptTokens ?? 0;
        if (tokens <= 0)
            return;

        var counted = await _counter.CountAsync(
            new TokenCountRequest(sent, tools, new LlmRequestOptions { Think = turn.Think }, Basis: TokenCountBasis.Sent), cancellationToken);
        if (counted is null)
        {
            _calibration.Observe(turn.PromptFamily ?? IBackendScheduler.DefaultFamily, requestChars, tokens - imageTokens);
            return;
        }

        var ours = counted.Total + imageTokens;
        if (ours != tokens)
            _logger.LogWarning(
                "Counted {Counted} prompt tokens for a request of conversation {Conversation}; the backend reports {Reported}",
                ours, turn.ConversationId, tokens);
    }

    /// <summary>
    /// One model generation: calls the backend with <paramref name="tools"/> on offer, yields the token
    /// and thinking events as they arrive, and leaves the generation's reply text, tool calls, usage
    /// and any backend failure in <paramref name="step"/>, its reasoning there too. The reply text is also added to
    /// <paramref name="streamed"/> and the reasoning to <paramref name="thinking"/>.
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> StreamStepAsync(
        IReadOnlyList<LlmMessage> working,
        IReadOnlyList<LlmToolDefinition> tools,
        AgentTurn turn,
        StepState step,
        StringBuilder streamed,
        StringBuilder thinking,
        string? toolChoice,
        int turnStart,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TimeSpan? emptyAfterSilence = null)
    {
        // Drive the chunk stream through a manual enumerator: a mid-stream failure must be
        // captured and surfaced as a terminal error event, and C# forbids `yield` in a catch.
        var stepTokens = await _fitter.StepTokensAsync(cancellationToken);
        if (turn.MaxReplyTokens is { } cap)
            stepTokens = Math.Min(stepTokens, Math.Max(1, cap));
        await using var chunks = _scheduler
            .ChatStreamAsync(
                turn.PromptFamily, working, tools,
                new LlmRequestOptions
                {
                    Think = turn.Think, MaxTokens = stepTokens, ToolChoice = toolChoice, TurnStart = turnStart, EmptyAfterSilence = emptyAfterSilence,
                }, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var looping = new RepetitionWatch();
        var replyLoop = turn.MaxReplyTokens is null ? null : new RepetitionWatch();
        var marker = new SteerMarkerGuard();
        while (true)
        {
            LlmStreamChunk? chunk = null;
            try
            {
                if (await chunks.MoveNextAsync())
                    chunk = chunks.Current;
            }
            catch (OperationCanceledException)
            {
                throw; // genuine cancellation (e.g. the client disconnected) — let it propagate
            }
            catch (ContextExceededException ex)
            {
                step.Overflow = ex;
                step.Error = ex.Message;
            }
            catch (Exception ex)
            {
                step.Error = ex.Message;
            }

            if (step.Error is not null || chunk is null)
                break;

            var loopedReply = false;
            if (!string.IsNullOrEmpty(chunk.ContentDelta) && marker.Feed(chunk.ContentDelta) is { Length: > 0 } shown)
            {
                step.Content.Append(shown);
                streamed.Append(shown);
                yield return AgentEvent.Token(shown);
                // A bounded reply stuck repeating one piece is stopped where it stands; the text so far is the reply.
                loopedReply = replyLoop?.Observe(shown) == true;
            }

            if (loopedReply)
            {
                _logger.LogWarning(
                    "Model repeated {Loop} in its reply; stopped the generation for conversation {Conversation}",
                    replyLoop!.Loop, turn.ConversationId);
                // What stands is the reply up to where it began to repeat.
                var kept = RepetitionWatch.WithoutLoop(step.Content.ToString());
                step.Content.Clear().Append(kept);
                break;
            }

            if (!string.IsNullOrEmpty(chunk.ThinkingDelta))
            {
                thinking.Append(chunk.ThinkingDelta);
                step.Reasoning.Append(chunk.ThinkingDelta);
                yield return AgentEvent.Thinking(chunk.ThinkingDelta);

                // Reasoning stuck repeating one piece never ends on its own before the token cap, minutes
                // away; the generation is stopped here and reads as one that wrote nothing.
                if (looping.Observe(chunk.ThinkingDelta))
                {
                    _logger.LogWarning(
                        "Model repeated {Loop} in its reasoning; stopped the generation for conversation {Conversation}",
                        looping.Loop, turn.ConversationId);
                    break;
                }
            }

            // Tool calls arrive complete in one frame — capture, don't accumulate.
            if (chunk.ToolCalls is { Count: > 0 })
                step.ToolCalls = chunk.ToolCalls.ToList();

            // Token counts ride the terminal done frame of this generation.
            if (chunk.Usage is not null)
                step.Usage = chunk.Usage;

            if (chunk.Done)
            {
                step.FinishReason = chunk.FinishReason;
                break;
            }
        }

        // A reply's held start is shown now, unless it is a steering marker line.
        if (marker.Finish() is { Length: > 0 } rest)
        {
            step.Content.Append(rest);
            streamed.Append(rest);
            yield return AgentEvent.Token(rest);
        }
    }

    /// <summary>
    /// Dispatch one tool round concurrently and return one timed output per call, in input order. A call
    /// that repair refused yields its refusal string instead of executing.
    /// </summary>
    private async Task<ToolExecution[]> DispatchRoundAsync(
        IReadOnlyList<PreparedCall> toolCalls,
        AgentTurn turn,
        HookRunner hooks,
        int round,
        IToolDispatcher dispatcher,
        IFileMount results,
        CancellationToken cancellationToken)
    {
        var files = turn.Files;
        return await Task.WhenAll(toolCalls.Select(async prepared =>
        {
            var call = prepared.Call;
            if (prepared.Refusal is not null)
                return new ToolExecution(prepared.Refusal, 0, IsError: true);

            if (await hooks.BeforeCallAsync(new HookCall(call, prepared.Tool), round, cancellationToken) is { } stopped)
            {
                turn.CallStopped?.Invoke(call.Name.Name, stopped.Held);
                return new ToolExecution(ToolOutput.Failure(stopped.Text).Summary, 0, IsError: true, Refused: true, Stopped: true, StoppedBy: stopped.Run);
            }

            // The loop keeps the todo list, so it answers todowrite itself.
            if (call.Name.Name == TodoWriteTool.Name)
            {
                var answer = TodoWriteTool.Write(call, out _);
                return new ToolExecution(answer.Summary, 0, answer.Data, answer.IsError, Outcome: answer.Outcome);
            }

            var started = Stopwatch.GetTimestamp();
            // The loop holds the turn's results whole, so it answers their mount; a host's own mounts stand beside it.
            var output = !FileTools.Handles(call.Name.Name) ? await dispatcher.ExecuteAsync(call, cancellationToken)
                : files is null ? await FileTools.ExecuteAsync(call, [results], cancellationToken)
                : await files.ExecuteAsync(call, results, cancellationToken);
            return new ToolExecution(
                output.Interrupts ? _cutCallNote : output.Summary,
                output.DurationMs ?? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                output.Data, output.IsError, output.Terminate, Pending: output.Pending, EndsTurn: output.EndsTurn,
                Outcome: output.Outcome, Question: output.Question, Images: output.Images, Permission: output.Permission,
                Repeat: output.Repeat, Interrupts: output.Interrupts, Closes: output.Closes, Refused: output.Refused,
                Skill: output.Skill);
        }));
    }

    /// <summary>
    /// The messages a turn opens with: the system prompt, the preamble, the replayed history, and
    /// the prompt with its attachments. The prompt is not yet in the store — it is persisted with the whole turn at
    /// completion.
    /// </summary>
    private async Task<(List<LlmMessage> Working, int TurnStart, string? Reminder)> OpeningAsync(
        AgentTurn turn, (IReadOnlyList<TodoItem> Todos, string? CallId)? todos, CancellationToken cancellationToken)
    {
        var working = new List<LlmMessage> { LlmMessage.System(turn.SystemPrompt) };
        if (!string.IsNullOrWhiteSpace(turn.Preamble))
            working.Add(LlmMessage.System(turn.Preamble));

        // A turn that names its speaker is a turn in a conversation several people share, so the
        // history replays with speakers too — the live prompt and the transcript above it are
        // attributed the same way or not at all, never one of each.
        working.AddRange(await _conversationStore.GetModelContextAsync(
            turn.Plugin, turn.ConversationId, turn.Speaker is not null, cancellationToken));

        // Where the turn's own messages begin: what stands before it is history a summary may replace.
        var turnStart = working.Count;

        // The todo list of a conversation whose summary folded the call that wrote it is shown beside the
        // message, as Hermes shows it after compression.
        var reminder = string.Join("\n\n", new[] { turn.Reminder, TodoSnapshotDue(working, todos) }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        // A continuation has no prompt of its own: what it says is what the unfinished turn it picks up has already said.
        if (turn.Continuation)
        {
            if (reminder.Length > 0)
                working.Add(LlmMessage.User(reminder));
            await InWordsAsync(working, cancellationToken);
            return (working, turnStart, reminder.Length > 0 ? reminder : null);
        }

        var message = SpeakerAttribution.Compose(turn.Speaker, turn.UserPrompt);
        working.Add(AttachmentMessage.User(ModelContextProjection.WithReminder(message, reminder), turn.Attachments));
        await InWordsAsync(working, cancellationToken);
        return (working, turnStart, reminder.Length > 0 ? reminder : null);
    }

    // With an image reader of its own, every picture the opening carries is read into words before the model is asked.
    private async Task InWordsAsync(List<LlmMessage> working, CancellationToken cancellationToken)
    {
        if (!_pictures.OwnReader)
            return;
        for (var i = 0; i < working.Count; i++)
            working[i] = await _pictures.InWordsAsync(working[i], cancellationToken);
    }

    /// <summary>
    /// The snapshot of the todo list to show the model, when the list has unfinished items and neither the call
    /// that wrote it nor a snapshot is in <paramref name="working"/>; null otherwise.
    /// </summary>
    private static string? TodoSnapshotDue(IReadOnlyList<LlmMessage> working, (IReadOnlyList<TodoItem> Todos, string? CallId)? todos)
    {
        if (todos is not { } list || TodoWriteTool.Snapshot(list.Todos) is not { } snapshot)
            return null;
        if (list.CallId is { } callId && working.Any(m => m.ToolCalls?.Any(c => c.Id == callId) == true))
            return null;
        return working.Any(m => m.Role == LlmRole.User && m.Content.Contains(TodoWriteTool.SnapshotHeader, StringComparison.Ordinal))
            ? null
            : snapshot;
    }

    /// <summary>
    /// Brings an unfinished turn's rounds into the request as the live loop wrote them: each response's calls, then
    /// one result per call, as the model read it. A call with no recorded result is answered with
    /// <see cref="ConversationOptions.CutCallNote"/>, and that answer is written as the call's result, so the call is
    /// not asked about again by a turn that is cut off once more. Nothing runs again.
    /// </summary>
    private async Task ResumeAsync(
        AgentTurn turn, UnfinishedTurn resumed, TurnLog log, List<LlmMessage> working, List<RecordedToolCall> trajectory,
        OrderedDictionary<string, HeldResult> held, CancellationToken cancellationToken)
    {
        var index = 0;
        foreach (var round in resumed.Rounds)
        {
            if (round.Steer is { } steer)
            {
                log.Steers.Add(steer);
                working.Add(LlmMessage.User(SteerMarker.Wrap(steer.Text)));
                continue;
            }

            working.Add(LlmMessage.AssistantToolCalls([.. round.Calls]));
            foreach (var call in round.Calls)
            {
                var result = round.Results.FirstOrDefault(r => r.CallId == call.Id);
                if (result is null)
                {
                    result = new RecordedToolCall(call.Name, call.Arguments, _cutCallNote, 0, IsError: true, CallId: call.Id, Round: index);
                    await log.ResultAsync(result);
                }

                trajectory.Add(result);
                if (call.Id is { } id)
                    held[id] = new HeldResult(result.Summary, call.Name.Name);
                working.Add(LlmMessage.Tool(call.Name, result.Read ?? result.Summary, call.Id).EndingWith(result.Skill, result.IsError));
            }

            index++;
        }

        // What the turn's requests were sent without before it was cut off stays out of them.
        ModelContextProjection.Clear(
            working, (await _conversationStore.GetReplayAsync(turn.Plugin, turn.ConversationId, cancellationToken)).Cleared);
    }

    // Delivers what the person steered into the turn: each message stands as its own user message in the marker, after
    // `before` when the turn is past its reply, and is written as a step of the turn. `replyAt` is how much of the turn's
    // reply stood when the steers were taken while it was written; the last of them carries the note that the reply is
    // already shown, so the model goes on from it.
    private async Task<IReadOnlyList<SteerInput>> TakeSteersAsync(
        AgentTurn turn, bool closing, TurnLog log, List<LlmMessage> working, List<RecordedToolCall> trajectory,
        StringBuilder thinking, CancellationToken cancellationToken, LlmMessage? before = null, int? replyAt = null)
    {
        if (turn.Steers is not { } source)
            return [];

        var taken = await source(closing, cancellationToken);
        if (taken.Count == 0)
            return taken;

        if (before is { Content.Length: > 0 })
            working.Add(before);
        for (var i = 0; i < taken.Count; i++)
        {
            var input = taken[i];
            var steer = new TurnSteer(input.Text, input.MessageId, _clock.GetUtcNow(), trajectory.Count, replyAt);
            var read = SteerMarker.Wrap(input.Text);
            if (replyAt is not null && i == taken.Count - 1)
                read += "\n\n" + _options.LateSteerNote;
            working.Add(LlmMessage.User(read));
            await log.SteerAsync(steer, thinking);
        }

        _logger.LogInformation("Conversation {Conversation} took {Count} steered message(s)", turn.ConversationId, taken.Count);
        return taken;
    }

    /// <summary>
    /// The steps one turn writes as it runs (<see cref="TurnStep"/>, <see cref="TurnResult"/>), failure-isolated like
    /// the turn's record: a write that fails is logged and the turn's end then carries its whole trajectory, so
    /// nothing a reader needs is missing from the end.
    /// </summary>
    private sealed class TurnLog(
        IConversationStore store, AgentTurn turn, DateTimeOffset startedAt, string? resumedKey, ILogger logger, TimeProvider clock)
    {
        private int _thinkingWritten;

        /// <summary>The key every step of the turn carries.</summary>
        public string Key { get; } = resumedKey ?? "u_" + Guid.NewGuid().ToString("N");

        /// <summary>Whether the turn's head is written: the turn has steps, or continues a turn that has.</summary>
        public bool Opened { get; private set; } = resumedKey is not null;

        /// <summary>What followed the prompt in the message the model was sent, recorded with the turn.</summary>
        public string? Reminder { get; set; }

        /// <summary>Whether every step the turn took is written, so that its end need carry none of them.</summary>
        public bool Covers => Opened && _failed == 0;

        private int _failed;

        /// <summary>Whether the turn was said to be over its budget.</summary>
        public bool OverBudget { get; set; }

        /// <summary>Ends the conversation's unfinished turns other than the one this turn continues.</summary>
        public async Task EndOthersAsync()
        {
            if (turn.Ephemeral)
                return;

            try
            {
                await store.InterruptUnfinishedAsync(turn.Plugin, turn.ConversationId, resumedKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not end the unfinished turns of conversation {Conversation}", turn.ConversationId);
            }
        }

        public async Task StepAsync(IReadOnlyList<LlmToolCall> calls, StringBuilder thinking)
        {
            if (turn.Ephemeral)
                return;

            try
            {
                if (!Opened)
                {
                    await store.AppendTurnStartAsync(turn.Plugin, Head(), CancellationToken.None);
                    Opened = true;
                }

                var written = thinking.ToString(_thinkingWritten, thinking.Length - _thinkingWritten);
                await store.AppendTurnStepAsync(
                    turn.Plugin,
                    new TurnStep(Key, turn.ConversationId, clock.GetUtcNow(), [.. calls], written.Length == 0 ? null : written),
                    CancellationToken.None);
                _thinkingWritten = thinking.Length;
            }
            catch (Exception ex)
            {
                _failed++;
                logger.LogWarning(ex, "Failed to write a step of conversation {Conversation}", turn.ConversationId);
            }
        }

        /// <summary>The steers the turn took, in the order delivered.</summary>
        public List<TurnSteer> Steers { get; } = [];

        /// <summary>The times a stop gate sent the reply back.</summary>
        public List<TurnGate> Gates { get; } = [];

        /// <summary>The turn's hooks, whose answers are recorded with it.</summary>
        public HookRunner? Hooks { get; set; }

        /// <summary>When the turn picked up after a restart.</summary>
        public List<TurnResume> Resumes { get; } = [];

        public async Task SteerAsync(TurnSteer steer, StringBuilder thinking)
        {
            Steers.Add(steer);
            if (turn.Ephemeral)
                return;

            try
            {
                if (!Opened)
                {
                    await store.AppendTurnStartAsync(turn.Plugin, Head(), CancellationToken.None);
                    Opened = true;
                }

                var written = thinking.ToString(_thinkingWritten, thinking.Length - _thinkingWritten);
                await store.AppendTurnStepAsync(
                    turn.Plugin,
                    new TurnStep(Key, turn.ConversationId, steer.At, [], written.Length == 0 ? null : written, steer),
                    CancellationToken.None);
                _thinkingWritten = thinking.Length;
            }
            catch (Exception ex)
            {
                _failed++;
                logger.LogWarning(ex, "Failed to write a steered message of conversation {Conversation}", turn.ConversationId);
            }
        }

        public async Task ResultAsync(RecordedToolCall call)
        {
            if (turn.Ephemeral)
                return;

            if (!Opened)
            {
                _failed++;
                return;
            }

            try
            {
                await store.AppendTurnResultAsync(
                    turn.Plugin, new TurnResult(Key, turn.ConversationId, clock.GetUtcNow(), call), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _failed++;
                logger.LogWarning(ex, "Failed to write a result of conversation {Conversation}", turn.ConversationId);
            }
        }

        /// <summary>The reasoning the steps did not take with them: all of it when the end carries the trajectory.</summary>
        public string Unwritten(string thinking) => Covers && _thinkingWritten <= thinking.Length ? thinking[_thinkingWritten..] : thinking;

        private ConversationTurnRecord Head() => new()
        {
            ConversationId = turn.ConversationId,
            UserDisplay = turn.UserDisplay,
            StartedAt = startedAt,
            CompletedAt = startedAt,
            UserPrompt = turn.UserPrompt,
            Reminder = Reminder,
            Memories = turn.MemoryUses is { Count: > 0 } heldUses ? heldUses : null,
            PastFound = turn.PastFound is { Count: > 0 } heldPast ? heldPast : null,
            Attachments = turn.Attachments.Count > 0 ? turn.Attachments.Select(a => a.Attachment).ToList() : null,
            SystemPromptHash = turn.SystemPromptHash ?? PromptHash.Short(turn.SystemPrompt),
            Tools = [],
            Iterations = 0,
            Outcome = TurnOutcome.Unfinished,
            Think = turn.Think,
            TurnKey = Key,
            Continues = turn.ContinuesKey,
            Unattended = turn.Unattended ? true : null,
            Source = turn.Source,
            MessageId = turn.MessageId,
        };
    }

    /// <summary>
    /// Appends one completed turn to the canonical conversation store, failure-isolated: a store write
    /// error is logged, never propagated — a turn must not fail over its own bookkeeping. Returns the id
    /// the turn was stored under, or 0 when the write failed and the turn has no durable handle. The
    /// write is not tied to the caller's token: a turn that was cancelled is recorded as cancelled.
    /// </summary>
    private async Task<long> PersistTurnAsync(
        AgentTurn turn, TurnLog log, DateTimeOffset startedAt, IReadOnlyList<RecordedToolCall> trajectory,
        int iterations, TurnOutcome outcome, string? final, LlmUsage? usage, string? error, string? thinking)
    {
        if (turn.Ephemeral)
            return 0;

        try
        {
            return await _conversationStore.AppendTurnAsync(turn.Plugin, new ConversationTurnRecord
            {
                ConversationId = turn.ConversationId,
                UserDisplay = turn.UserDisplay,
                StartedAt = startedAt,
                CompletedAt = _clock.GetUtcNow(),
                UserPrompt = turn.UserPrompt,
                Reminder = log.Reminder,
                Memories = turn.MemoryUses is { Count: > 0 } uses ? uses : null,
                PastFound = turn.PastFound is { Count: > 0 } found ? found : null,
                Past = final is { Length: > 0 } && turn.PastDrawnOn?.Invoke(final) is { Count: > 0 } drawnOn ? drawnOn : null,
                Attachments = turn.Attachments.Count > 0 ? turn.Attachments.Select(a => a.Attachment).ToList() : null,
                // Prefer the host's template fingerprint (tracks prompt EDITS, not injected lists);
                // fall back to hashing the whole assembled prompt for hosts that don't supply one.
                SystemPromptHash = turn.SystemPromptHash ?? PromptHash.Short(turn.SystemPrompt),
                // A turn whose steps are all written ends with none of them: the store reads them back by the key.
                Tools = log.Covers ? [] : trajectory,
                Steers = log.Covers || log.Steers.Count == 0 ? null : [.. log.Steers],
                Gates = log.Gates.Count == 0 ? null : [.. log.Gates],
                Hooks = log.Hooks?.Runs is { Count: > 0 } ran ? ran : null,
                Resumes = log.Resumes.Count == 0 ? null : [.. log.Resumes],
                Iterations = iterations,
                Outcome = outcome,
                Think = turn.Think,
                Thinking = log.Unwritten(thinking ?? "") is { Length: > 0 } unwritten ? unwritten : null,
                TurnKey = log.Opened ? log.Key : null,
                Continues = turn.ContinuesKey,
                Unattended = turn.Unattended ? true : null,
                Source = turn.Source,
                MessageId = turn.MessageId,
                Final = final,
                Usage = usage,
                Error = error,
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Defence in depth: never fail a turn over persisting its record. The turn is unaddressable
            // after this — 0 says so, and a surface that can't name the turn simply offers nothing to act
            // on rather than pointing at whatever id happens to be nearby.
            _logger.LogWarning(ex, "Failed to persist conversation turn for {Conversation}", turn.ConversationId);
            return 0;
        }
    }

    /// <summary>
    /// How long the model may be silent where the reply that stands had finished the todo list and only the marking was left. The
    /// person has the whole answer, so nothing more is a right end, and the turn does not wait the backend's full time for it.
    /// </summary>
    private static readonly TimeSpan SilenceAfterTheList = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Whether the turn, sent on by the todo gate after <paramref name="sentOnAt"/> calls, has since done nothing but mark its
    /// list, and no item of it is open.
    /// </summary>
    private static bool OnlyMarkedSince(int? sentOnAt, IReadOnlyList<RecordedToolCall> calls, IReadOnlyList<TodoItem>? todos) =>
        sentOnAt is { } from && calls.Skip(from).All(c => c.Name.Name == TodoWriteTool.Name) && TodoWriteTool.Active(todos).Count == 0;

    /// <summary>What separates a reply a stop gate sent back from what the model writes after it.</summary>
    private const string GatedBreak = "\n\n";

    /// <summary>The words that open the message carrying the pictures a tool handed the model.</summary>
    internal const string ToolImagesNote = "[The tool attached the pictures it described. They are shown to you here, for this turn only.]";

    /// <summary>One tool call's raw output and how long the dispatch took.</summary>
    // Stopped = a hook kept the call from running.
    // Output = the model-facing summary; Data = the dispatcher's optional surface card
    // (ToolOutput.Data) and Outcome its line for a surface, index-aligned to its call by Task.WhenAll's
    // input-order guarantee.
    private readonly record struct ToolExecution(
        string Output, long DurationMs, JsonElement? Data = null, bool IsError = false, bool Terminate = false,
        PendingConfirmation? Pending = null, bool EndsTurn = false, string? Outcome = null,
        ToolQuestion? Question = null, IReadOnlyList<LlmImage>? Images = null, ToolPermission? Permission = null,
        bool Repeat = false, bool Interrupts = false, bool Closes = false, bool Refused = false, LoadedSkill? Skill = null,
        bool Stopped = false, HookRun? StoppedBy = null);

    /// <summary>The most rounds of nothing but repeats (<see cref="ToolOutput.Repeat"/>) a turn does not count against its step limit.</summary>
    private const int MaxFreeRounds = 2;

    /// <summary>How many times a turn that wrote nothing after its tool results is asked again; the last asks with tools disabled.</summary>
    private const int MaxEmptyAsks = 2;

    // A call that ran and changed something: a tool whose class makes changes, answered without an error.
    private static bool MadeChange(RecordedToolCall call) =>
        !call.IsError && call.Kind is ToolKinds.Write or ToolKinds.Reversible;

    /// <summary>The longest opening line of a change's result that is told to a person as what was done.</summary>
    private const int MaxDoneLine = 240;

    // What the turn's changes came to in their results' own opening lines, or null when one of them is not a line to read:
    // data, markup, or longer than a sentence or two.
    private static string? DoneIn(IEnumerable<RecordedToolCall> trajectory)
    {
        var lines = trajectory.Where(MadeChange).Select(call => call.Summary.TrimStart().Split('\n')[0].Trim()).Distinct().ToList();
        return lines.TrueForAll(line => line.Length is > 0 and <= MaxDoneLine && line[0] is not ('{' or '[' or '<')) ? string.Join("\n", lines) : null;
    }
}

/// <summary>A result of the running turn, whole, and the tool that answered it.</summary>
internal readonly record struct HeldResult(string Text, string Tool);
