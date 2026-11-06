using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Drives the model↔tool agent loop. Application-agnostic: the host supplies the
/// tools, system prompt, and per-call gate via <see cref="AgentTurn"/>; this loop
/// only knows how to call the model, gate-then-dispatch tool calls, feed results
/// back, and persist the conversation.
///
/// One loop: <see cref="RunStreamAsync"/> is the implementation, and <see cref="RunAsync"/> reads the
/// buffered answer off the same stream, so the two can never behave differently.
///
/// A tool call is repaired before it is gated or dispatched: a name differing from an offered tool's
/// only in case is mapped to it, and the arguments are coerced and validated against the tool's JSON
/// Schema. A call to an unknown tool, one whose input still fails the schema, and the third identical
/// call in a row are answered with an error result the model reads and can correct, never dispatched
/// and never a failed turn. When <see cref="LlmAgentOptions.MaxIterations"/> is reached the model is
/// told so and takes one last step with no tools, and that step's text is the reply.
///
/// Each request is fitted to its slot's window before it is sent (<see cref="ContextFitter"/>): before
/// the turn's first request and before every round after a tool round, old tool outputs are cleared
/// and, if that is not enough, the replayed history is folded into a checkpoint. A request the backend
/// refuses as too large is reduced the same way and sent once more before the turn fails.
///
/// Persistence: each completed turn is appended to the canonical <see cref="IConversationStore"/> as
/// one rich <see cref="ConversationTurnRecord"/> — the user prompt, the model's thinking, this turn's
/// full tool trajectory, the final reply, token usage and outcome. That single append-only log is BOTH
/// the model's continuity memory and the durable record mined for self-improvement. The model only
/// replays a projection of it (<see cref="IConversationStore.GetModelContextAsync"/>): the prompt, the tool
/// calls and the final reply of prior turns, plus the latest checkpoint summary. A past call's OUTPUT
/// is not replayed — the projection stands a placeholder in its place, so follow-ups re-query live
/// data fresh (<see cref="Conversation.ModelContextProjection"/>).
/// </summary>
public class LlmAgent : ILlmAgent
{
    private readonly IBackendScheduler _scheduler;
    private readonly IToolDispatcher _dispatcher;
    private readonly IConversationStore _conversationStore;
    private readonly ContextFitter _fitter;
    private readonly TokenCalibration _calibration;
    private readonly ILlmImageInput _images;
    private readonly LlmAgentOptions _options;
    private readonly ILogger<LlmAgent> _logger;

    public LlmAgent(
        IBackendScheduler scheduler,
        IToolDispatcher dispatcher,
        IConversationStore conversationStore,
        ContextFitter fitter,
        TokenCalibration calibration,
        ILlmImageInput images,
        IOptions<LlmAgentOptions> options,
        ILogger<LlmAgent> logger)
    {
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _conversationStore = conversationStore;
        _fitter = fitter;
        _calibration = calibration;
        _images = images;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// How many times one turn may be re-prompted after <see cref="AgentTurn.ReviewReply"/> rejects
    /// a reply. Two: a review asks several questions, and the second attempt at one fault can commit
    /// another; a model that repeats itself past that is not talked round by more attempts.
    /// </summary>
    private const int MaxReplyRetries = 2;

    /// <summary>How much of the failing tool's last answer the closing step is shown.</summary>
    private const int MaxFailureShown = 600;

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
        var startedAt = DateTimeOffset.UtcNow;
        var trajectory = new List<RecordedToolCall>();
        var iterationsRun = 0;
        // The model's reasoning across the WHOLE turn (every round), captured for the record only —
        // never replayed into the model's context.
        var thinking = new StringBuilder();
        // The reply text handed to the caller since the turn began or since its last text reset. A turn
        // that is stopped is recorded with THIS rather than with nothing: the text was generated, it was
        // shown, and a record that omits it makes the surfaces reading that record disagree with the one
        // that watched it arrive.
        var streamed = new StringBuilder();
        // A terminal record was emitted (Ok/Error/CapHit). The finally then captures only the case
        // we can't reach in-body: cancellation / an exception unwinding the iterator before a finish.
        var recorded = false;
        var replyRetries = 0;
        var emptyAsked = false;
        // A summary that could not be written is not tried again by the next round of this turn; an
        // overflow still tries it.
        var summaryFailed = false;

        var (working, turnStart) = await OpeningAsync(turn, cancellationToken);

        var tools = OfferedTools(turn);
        var gate = turn.Gate;
        // Monotonic across the whole turn (every round), so a call the backend gave no id gets a unique,
        // stable one that pairs its tool.start with its tool.result.
        var toolCallSeq = 0;
        var usedCallIds = new HashSet<string>(StringComparer.Ordinal);
        var repeats = new RepeatedCallGuard();
        // The tool whose results have failed or been refused this many times in a row, and the run so far.
        string? failingTool = null;
        var failureRun = 0;
        string? stuckTool = null;
        // What the failing tool last answered, for the closing step to tell the person.
        string? lastFailure = null;

        try
        {
            for (var iteration = 0; iteration < _options.MaxIterations; iteration++)
            {
                iterationsRun = iteration + 1;
                tools = OfferedTools(turn);

                // Checked before the turn's first request and again before each round that follows a
                // tool round, so a turn that gathers a lot is fitted as it grows.
                var fitted = new FitResult();
                await foreach (var fitEvent in FitAsync(
                    turn, working, tools, turnStart, overflowed: false, allowSummary: !summaryFailed, fitted, cancellationToken))
                    yield return fitEvent;
                var fit = fitted.Fit;
                turnStart = fit.TurnStart;
                summaryFailed |= fit.SummaryFailed;

                // An overflow is answered once per request: the context is reduced as far as it will
                // go and the same request goes again.
                var overflowRetried = false;
                // The turn's opening calls stand where the first model response would: its first round is
                // theirs, and the model is first asked after their results.
                var opening = iteration == 0 && turn.OpeningCalls.Count > 0;
                var step = new StepState { ToolCalls = opening ? [.. turn.OpeningCalls] : null };
                while (!opening)
                {
                    step = new StepState();
                    var requestChars = TokenCalibration.Characters(working, tools);
                    var imageTokens = TokenCalibration.Images(working) * _images.Current.TokensPerImage;
                    await foreach (var streamEvent in StreamStepAsync(
                        working, tools, turn, step, streamed, thinking, cancellationToken))
                        yield return streamEvent;

                    Calibrate(turn, requestChars, imageTokens, step);
                    if (step.Overflow is null || overflowRetried)
                        break;

                    overflowRetried = true;
                    _logger.LogWarning(
                        "The backend refused a request of conversation {Conversation} as too large; compacting and retrying once",
                        turn.ConversationId);
                    var refitted = new FitResult();
                    await foreach (var fitEvent in FitAsync(
                        turn, working, tools, turnStart, overflowed: true, allowSummary: true, refitted, cancellationToken))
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

                if (usage is not null)
                    yield return AgentEvent.StepEnded(usage);

                if (error is not null)
                {
                    await PersistTurnAsync(turn, startedAt, trajectory, iterationsRun, TurnOutcome.Error, null, null, error, thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.Error(error);
                    yield break;
                }

                if (toolCalls is { Count: > 0 })
                {
                    // A tool round emits no user-facing prose; intermediate content is NOT replayed.
                    // Surface per-tool events: all tool.start (input order) BEFORE dispatch, then all
                    // tool.result (input order) after — a deterministic, batched order that matches the
                    // model-feedback append order below.
                    // Each call is named once, up front, so the matching tool.start/tool.result (emitted
                    // in separate loops, same index order) carry the SAME id, and so does the dispatcher.
                    // Each is then repaired against the offered tools: the call the model sees, the
                    // events carry and the dispatcher receives is the repaired one.
                    var prepared = new List<PreparedCall>(toolCalls.Count);
                    // A call refused for its input and then sent again unchanged will be refused the same
                    // way every time, so the second one ends the tool rounds.
                    string? refusedAgain = null;
                    foreach (var call in toolCalls)
                    {
                        var id = !string.IsNullOrEmpty(call.Id) && usedCallIds.Add(call.Id)
                            ? call.Id
                            : MintCallId(ref toolCallSeq, usedCallIds);
                        var candidate = ToolCallRepair.Prepare(call with { Id = id }, tools);
                        // Every call is counted, so a loop is seen whether or not its calls were valid.
                        if (repeats.IsRepeat(candidate.Call) && candidate.Refusal is null)
                            candidate = candidate with { Refusal = RepeatedCallGuard.Refusal(candidate.Call.Name) };
                        else if (candidate.Refusal is not null && candidate.Tool is not null && repeats.Run >= 2)
                            refusedAgain ??= candidate.Call.Name.Name;
                        prepared.Add(candidate);
                    }

                    var calls = prepared.Select(p => p.Call).ToList();
                    working.Add(LlmMessage.AssistantToolCalls(calls));
                    // What a surface shows of each call: its title, filled from the arguments, and its class.
                    var titles = prepared.Select(p => ToolTitle.Fill(p.Tool?.Title, p.Call.Arguments)).ToList();
                    for (int i = 0; i < calls.Count; i++)
                        yield return AgentEvent.ToolStart(calls[i].Name, calls[i].Arguments, calls[i].Id, titles[i], prepared[i].Tool?.Kind);

                    var outputs = await DispatchRoundAsync(prepared, gate, turn.Dispatcher ?? _dispatcher, cancellationToken);

                    for (int i = 0; i < calls.Count; i++)
                    {
                        var limit = prepared[i].Tool?.ResultLimit ?? _options.MaxToolOutputChars;
                        var read = ToolResultText.Truncate(outputs[i].Output, limit);
                        if (!outputs[i].IsError && prepared[i].Refusal is null && repeats.AnsweredBefore(calls[i], outputs[i].Output))
                            read += RepeatedCallGuard.SameAnswerNote;
                        working.Add(LlmMessage.Tool(calls[i].Name, read, calls[i].Id));
                        // The model only sees the string Output (above); the structured Data card is NOT
                        // replayed to the model, but IS persisted in the trajectory so a surface can
                        // re-scaffold the §5·a tool.result (summary + card) from history.
                        trajectory.Add(new RecordedToolCall(
                            calls[i].Name, calls[i].Arguments, outputs[i].Output, outputs[i].DurationMs, outputs[i].Data,
                            outputs[i].IsError, outputs[i].Pending, titles[i], prepared[i].Tool?.Kind, outputs[i].Outcome,
                            outputs[i].Question));
                        // Data also rides the live event untouched to the streaming surface.
                        yield return AgentEvent.ToolResult(
                            calls[i].Name, outputs[i].Output, calls[i].Id, outputs[i].Data, outputs[i].IsError,
                            outputs[i].DurationMs, outputs[i].Refused, outputs[i].Pending, outputs[i].Outcome, calls[i].Arguments);
                    }

                    // Pictures a tool hands the model stand in one message after the round's results.
                    var shown = outputs.Where(o => o.Images is { Count: > 0 }).SelectMany(o => o.Images!).ToList();
                    if (shown.Count > 0)
                        working.Add(LlmMessage.User(ToolImagesNote, shown));

                    // A round whose every result says the turn is over, or one that holds a result that
                    // hands the turn to the person, ends it here: the tools' results
                    // are the answer, and the reply is whatever was written beside them.
                    if (outputs.All(o => o.Terminate) || outputs.Any(o => o.EndsTurn))
                    {
                        var closed = streamed.ToString().Trim();
                        var closedTurnId = await PersistTurnAsync(
                            turn, startedAt, trajectory, iterationsRun, TurnOutcome.Ok,
                            closed.Length == 0 ? null : closed, usage, null, thinking.ToString());
                        recorded = true;
                        yield return AgentEvent.Final(closed, usage, closedTurnId);
                        yield break;
                    }

                    // The same tool failing again and again, whatever it is asked, is not progress: the
                    // turn goes to its closing step, which tells the person what went wrong.
                    for (var i = 0; i < outputs.Length; i++)
                    {
                        if (!outputs[i].IsError && !outputs[i].Refused)
                        {
                            failingTool = null;
                            failureRun = 0;
                            continue;
                        }

                        lastFailure = outputs[i].Output;
                        if (string.Equals(failingTool, calls[i].Name.Name, StringComparison.Ordinal))
                        {
                            failureRun++;
                        }
                        else
                        {
                            failingTool = calls[i].Name.Name;
                            failureRun = 1;
                        }

                        if (_options.RepeatedFailureLimit > 0
                            && (failureRun >= _options.RepeatedFailureLimit
                                || string.Equals(refusedAgain, failingTool, StringComparison.Ordinal)))
                        {
                            stuckTool = failingTool;
                            break;
                        }
                    }

                    if (stuckTool is not null)
                        break;
                    continue;
                }

                // Final turn: review it, then persist the whole turn (the canonical record) and signal
                // completion.
                var text = content.ToString().Trim();

                // Nothing written right after tool results is a model that lost the thread between reading
                // and answering, and the results it needs are already in front of it: one more round is
                // asked for. An empty reply to the person's own message has nothing new to answer from.
                if (text.Length == 0 && !emptyAsked && working.Count > 0 && working[^1].Role == LlmRole.Tool)
                {
                    emptyAsked = true;
                    _logger.LogWarning(
                        "Model wrote nothing after its tool results; asking once more for conversation {Conversation}",
                        turn.ConversationId);
                    working.Add(LlmMessage.User(_options.EmptyAfterToolsNote));
                    continue;
                }

                var review = turn.ReviewReply?.Invoke(text) ?? ReplyReview.Accept;

                // Past the last re-prompt the reply stands as written: what a retry carries is a notice
                // of an attempt that will not come.
                if (review.WantsRetry && replyRetries >= MaxReplyRetries)
                    review = ReplyReview.Accept;

                if (review.HasAmendment)
                {
                    // The reply is already on the consumer's screen token by token, so the amendment is
                    // streamed too — a client that renders the live tokens and never re-reads the final
                    // text still sees it.
                    text += review.Amendment;
                    streamed.Append(review.Amendment);
                    yield return AgentEvent.Token(review.Amendment!);
                }

                if (review.WantsRetry && replyRetries < MaxReplyRetries)
                {
                    replyRetries++;
                    _logger.LogWarning(
                        "Reply rejected by the turn's review; re-prompting ({Attempt} of {Max}) for conversation {Conversation}",
                        replyRetries, MaxReplyRetries, turn.ConversationId);
                    // The rejected attempt is taken back: a surface that honours the reset clears it now,
                    // and the final text and the record hold only what the next attempt writes, so a
                    // claim the review found false is never the answer a person is left with.
                    streamed.Clear();
                    yield return AgentEvent.TextReset();
                    working.Add(LlmMessage.Assistant(content.ToString().Trim()));
                    working.Add(LlmMessage.User(review.FramedNudge));
                    continue;
                }

                // A turn that ran to completion and wrote nothing is not a success. Handing an empty
                // string to a surface is indistinguishable from being ignored, so it is recorded as
                // Empty and answered with something a person can hear. The canned reply is streamed as
                // a token as well as carried in the Final, because no token has been emitted at all
                // here and a client that renders the live stream and never re-reads the final text
                // would otherwise show an empty answer.
                if (string.IsNullOrWhiteSpace(text))
                {
                    _logger.LogWarning(
                        "Model produced an empty reply for conversation {Conversation} after {Iterations} iteration(s)",
                        turn.ConversationId, iterationsRun);
                    var emptyTurnId = await PersistTurnAsync(turn, startedAt, trajectory, iterationsRun, TurnOutcome.Empty, _options.EmptyReplyReply, usage, null, thinking.ToString());
                    recorded = true;
                    yield return AgentEvent.Token(_options.EmptyReplyReply);
                    yield return AgentEvent.Final(_options.EmptyReplyReply, usage, emptyTurnId);
                    yield break;
                }

                // Usage of the producing (final) call — the turn's context occupancy.
                var turnId = await PersistTurnAsync(turn, startedAt, trajectory, iterationsRun, TurnOutcome.Ok, text, usage, null, thinking.ToString());
                recorded = true;
                yield return AgentEvent.Final(text, usage, turnId);
                yield break;
            }

            if (stuckTool is null)
                _logger.LogWarning(
                    "Agent hit the {Max}-iteration cap for conversation {Conversation}",
                    _options.MaxIterations, turn.ConversationId);
            else
                _logger.LogWarning(
                    "The {Tool} tool failed {Count} times in a row for conversation {Conversation}; closing the turn without tools",
                    stuckTool, failureRun, turn.ConversationId);

            // The cap, and a tool failing again and again, end in a reply: the model is told why no tools
            // are left and takes one more step with none on offer, so what it has found is said rather than
            // thrown away.
            working.Add(LlmMessage.User(stuckTool is null
                ? _options.IterationLimitNote
                : _options.RepeatedFailureNote
                    .Replace("{tool}", stuckTool, StringComparison.Ordinal)
                    .Replace("{error}", ToolResultText.Truncate(lastFailure ?? "", MaxFailureShown), StringComparison.Ordinal)));
            await foreach (var fitEvent in FitAsync(
                turn, working, Array.Empty<LlmToolDefinition>(), turnStart, overflowed: false,
                allowSummary: !summaryFailed, new FitResult(), cancellationToken))
                yield return fitEvent;
            var closing = new StepState();
            await foreach (var streamEvent in StreamStepAsync(
                working, Array.Empty<LlmToolDefinition>(), turn, closing, streamed, thinking, cancellationToken))
                yield return streamEvent;

            if (closing.Usage is not null)
                yield return AgentEvent.StepEnded(closing.Usage);

            if (closing.Error is not null)
                _logger.LogWarning(
                    "The closing step after the iteration cap failed for conversation {Conversation}: {Error}",
                    turn.ConversationId, closing.Error);

            var cappedText = closing.Content.ToString().Trim();
            if (cappedText.Length > 0)
            {
                var closingReview = turn.ReviewReply?.Invoke(cappedText) ?? ReplyReview.Accept;
                if (closingReview.HasAmendment)
                {
                    cappedText += closingReview.Amendment;
                    streamed.Append(closingReview.Amendment);
                    yield return AgentEvent.Token(closingReview.Amendment!);
                }
            }
            else
            {
                // Nothing came of the closing step either. No token has reached a surface for it, so
                // the canned reply is streamed as well as carried in the Final.
                cappedText = stuckTool is null
                    ? _options.IterationLimitReply
                    : _options.RepeatedFailureReply.Replace("{tool}", stuckTool, StringComparison.Ordinal);
                yield return AgentEvent.Token(cappedText);
            }

            var cappedTurnId = await PersistTurnAsync(turn, startedAt, trajectory, iterationsRun, TurnOutcome.CapHit, cappedText, closing.Usage, null, thinking.ToString());
            recorded = true;
            yield return AgentEvent.Final(cappedText, closing.Usage, cappedTurnId);
        }
        finally
        {
            // Reached on normal completion (recorded already true → skip) AND on any exception
            // unwinding the iterator before a terminal record — including a consumer that stops
            // enumerating after Ctrl-C (disposal runs this finally). A genuine cancellation has the
            // token requested by now → Cancelled; an unexpected throw (e.g. a dispatcher that doesn't
            // swallow) records Error instead of masquerading as a user bail-out.
            //
            // The record carries whatever reply text was streamed before it ended. A surface that
            // watched the turn and one that reads it back afterwards must describe it the same way,
            // and a stopped turn holding nothing would make them describe two different things.
            if (!recorded)
                await PersistTurnAsync(turn, startedAt, trajectory, iterationsRun,
                    cancellationToken.IsCancellationRequested ? TurnOutcome.Cancelled : TurnOutcome.Error,
                    streamed.Length == 0 ? null : streamed.ToString(), null, null, thinking.ToString());
        }
    }

    /// <summary>
    /// The next unused call id of the form <c>tc_N</c>. A backend that names its calls keeps its names;
    /// one that does not (Ollama) gets these.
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
        public List<LlmToolCall>? ToolCalls { get; set; }
        public string? Error { get; set; }
        public LlmUsage? Usage { get; set; }

        /// <summary>Set when the backend refused the request as larger than the slot's window.</summary>
        public ContextExceededException? Overflow { get; set; }
    }

    /// <summary>
    /// Fits the request to the slot's window before it is sent; see <see cref="ContextFitter"/>.
    /// <paramref name="working"/> is rewritten in place.
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> FitAsync(
        AgentTurn turn, List<LlmMessage> working, IReadOnlyList<LlmToolDefinition> tools, int turnStart,
        bool overflowed, bool allowSummary, FitResult result,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = new ContextFitRequest
        {
            Plugin = turn.Plugin,
            ConversationId = turn.ConversationId,
            Family = turn.PromptFamily ?? IBackendScheduler.DefaultFamily,
            Messages = working,
            Tools = tools,
            TurnStart = turnStart,
            AttributeSpeakers = turn.Speaker is not null,
            Overflowed = overflowed,
            AllowSummary = allowSummary,
        };

        // The summary is a model call a surface would otherwise wait on in silence, so it is announced
        // before it starts.
        var clearing = await _fitter.ClearAsync(request, cancellationToken);
        if (clearing.Cleared > 0)
            yield return AgentEvent.Compacting(CompactionStage.Clearing);

        if (!clearing.NeedsSummary)
        {
            result.Fit = clearing.ToFit(turnStart);
            yield break;
        }

        yield return AgentEvent.Compacting(CompactionStage.Summarizing);
        result.Fit = await _fitter.SummarizeAsync(request, clearing, cancellationToken);
    }

    /// <summary>Carries the outcome of <see cref="FitAsync"/>, which streams events and cannot return it.</summary>
    private sealed class FitResult
    {
        public ContextFit Fit { get; set; } = null!;
    }

    /// <summary>
    /// Teaches the token estimate what the backend counted for the request just sent: from the usage a
    /// finished step reports, or from the figures an overflow refusal carries. What the request's images
    /// took is taken off first, since the estimate counts them apart from the characters.
    /// </summary>
    private void Calibrate(AgentTurn turn, int requestChars, int imageTokens, StepState step)
    {
        var tokens = step.Usage?.PromptTokens ?? step.Overflow?.PromptTokens ?? 0;
        if (tokens > 0)
            tokens -= imageTokens;
        _calibration.Observe(turn.PromptFamily ?? IBackendScheduler.DefaultFamily, requestChars, tokens);
    }

    /// <summary>
    /// One model generation: calls the backend with <paramref name="tools"/> on offer, yields the token
    /// and thinking events as they arrive, and leaves the generation's reply text, tool calls, usage
    /// and any backend failure in <paramref name="step"/>. The reply text is also added to
    /// <paramref name="streamed"/> and the reasoning to <paramref name="thinking"/>.
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> StreamStepAsync(
        IReadOnlyList<LlmMessage> working,
        IReadOnlyList<LlmToolDefinition> tools,
        AgentTurn turn,
        StepState step,
        StringBuilder streamed,
        StringBuilder thinking,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Drive the chunk stream through a manual enumerator: a mid-stream failure must be
        // captured and surfaced as a terminal error event, and C# forbids `yield` in a catch.
        var stepTokens = await _fitter.StepTokensAsync(cancellationToken);
        await using var chunks = _scheduler
            .ChatStreamAsync(
                turn.PromptFamily, working, tools,
                new LlmRequestOptions { Think = turn.Think, MaxTokens = stepTokens }, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        var looping = new RepetitionWatch();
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

            if (!string.IsNullOrEmpty(chunk.ContentDelta))
            {
                step.Content.Append(chunk.ContentDelta);
                streamed.Append(chunk.ContentDelta);
                yield return AgentEvent.Token(chunk.ContentDelta);
            }

            if (!string.IsNullOrEmpty(chunk.ThinkingDelta))
            {
                thinking.Append(chunk.ThinkingDelta);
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
                break;
        }
    }

    /// <summary>
    /// Dispatch one tool round concurrently and return one timed output per call, in input order. A call
    /// that repair refused, or that the gate refuses, yields its refusal string instead of executing.
    /// </summary>
    private async Task<ToolExecution[]> DispatchRoundAsync(
        IReadOnlyList<PreparedCall> toolCalls,
        Func<LlmToolCall, ToolGate>? gate,
        IToolDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        return await Task.WhenAll(toolCalls.Select(async prepared =>
        {
            var call = prepared.Call;
            if (prepared.Refusal is not null)
                return new ToolExecution(prepared.Refusal, 0, IsError: true);

            var decision = gate?.Invoke(call) ?? ToolGate.Allow;
            if (!decision.Allowed)
            {
                return new ToolExecution(
                    decision.RefusalMessage
                        ?? $"Refused: the '{call.Name}' tool is not permitted right now.",
                    0,
                    Refused: true);
            }

            var started = Stopwatch.GetTimestamp();
            var output = await dispatcher.ExecuteAsync(call, cancellationToken);
            return new ToolExecution(
                output.Summary,
                output.DurationMs ?? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                output.Data, output.IsError, output.Terminate, Pending: output.Pending, EndsTurn: output.EndsTurn,
                Outcome: output.Outcome, Question: output.Question, Images: output.Images);
        }));
    }

    /// <summary>
    /// The messages a turn opens with: the system prompt, the replayed history, the turn's context, and
    /// the prompt with its attachments. The prompt is not yet in the store — it is persisted with the whole turn at
    /// completion.
    /// </summary>
    private async Task<(List<LlmMessage> Working, int TurnStart)> OpeningAsync(
        AgentTurn turn, CancellationToken cancellationToken)
    {
        var working = new List<LlmMessage> { LlmMessage.System(turn.SystemPrompt) };

        // A turn that names its speaker is a turn in a conversation several people share, so the
        // history replays with speakers too — the live prompt and the transcript above it are
        // attributed the same way or not at all, never one of each.
        working.AddRange(await _conversationStore.GetModelContextAsync(
            turn.Plugin, turn.ConversationId, turn.Speaker is not null, cancellationToken));

        // Where the turn's own messages begin: what stands before it is history a summary may replace.
        var turnStart = working.Count;

        // After the history, so a request differs from the previous one no earlier than here.
        if (!string.IsNullOrWhiteSpace(turn.Context))
            working.Add(LlmMessage.System(turn.Context));

        var message = SpeakerAttribution.Compose(turn.Speaker, turn.UserPrompt);
        working.Add(AttachmentMessage.User(
            string.IsNullOrWhiteSpace(turn.Reminder) ? message : $"{message}\n\n{turn.Reminder}", turn.Attachments));
        return (working, turnStart);
    }

    /// <summary>
    /// Appends one completed turn to the canonical conversation store, failure-isolated: a store write
    /// error is logged, never propagated — a turn must not fail over its own bookkeeping. Returns the id
    /// the turn was stored under, or 0 when the write failed and the turn has no durable handle. The
    /// write is not tied to the caller's token: a turn that was cancelled is recorded as cancelled.
    /// </summary>
    private async Task<long> PersistTurnAsync(
        AgentTurn turn, DateTimeOffset startedAt, IReadOnlyList<RecordedToolCall> trajectory,
        int iterations, TurnOutcome outcome, string? final, LlmUsage? usage, string? error, string? thinking)
    {
        try
        {
            return await _conversationStore.AppendTurnAsync(turn.Plugin, new ConversationTurnRecord
            {
                ConversationId = turn.ConversationId,
                UserDisplay = turn.UserDisplay,
                StartedAt = startedAt,
                CompletedAt = DateTimeOffset.UtcNow,
                UserPrompt = turn.UserPrompt,
                Attachments = turn.Attachments.Count > 0 ? turn.Attachments.Select(a => a.Attachment).ToList() : null,
                // Prefer the host's template fingerprint (tracks prompt EDITS, not injected lists);
                // fall back to hashing the whole assembled prompt for hosts that don't supply one.
                SystemPromptHash = turn.SystemPromptHash ?? PromptHash.Short(turn.SystemPrompt),
                Tools = trajectory,
                Iterations = iterations,
                Outcome = outcome,
                Think = turn.Think,
                Thinking = string.IsNullOrEmpty(thinking) ? null : thinking,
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

    /// <summary>The words that open the message carrying the pictures a tool handed the model.</summary>
    internal const string ToolImagesNote = "[The tool attached the pictures it described. They are shown to you here, for this turn only.]";

    /// <summary>One tool call's raw output and how long the dispatch took.</summary>
    // Output = the model-facing summary; Data = the dispatcher's optional surface card
    // (ToolOutput.Data) and Outcome its line for a surface, index-aligned to its call by Task.WhenAll's
    // input-order guarantee.
    private readonly record struct ToolExecution(
        string Output, long DurationMs, JsonElement? Data = null, bool IsError = false, bool Terminate = false,
        bool Refused = false, PendingConfirmation? Pending = null, bool EndsTurn = false, string? Outcome = null,
        ToolQuestion? Question = null, IReadOnlyList<LlmImage>? Images = null);

    /// <summary>The tools a request is sent with: the turn's own, then any it has made available since.</summary>
    private static IReadOnlyList<LlmToolDefinition> OfferedTools(AgentTurn turn)
    {
        if (turn.ExtraTools?.Invoke() is not { Count: > 0 } extra)
            return turn.Tools;

        var offered = new List<LlmToolDefinition>(turn.Tools.Count + extra.Count);
        offered.AddRange(turn.Tools);
        foreach (var tool in extra)
            if (offered.TrueForAll(t => t.Name != tool.Name))
                offered.Add(tool);
        return offered;
    }
}
