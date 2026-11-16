using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>One frame as the log holds it: already written as the SSE event it is sent as.</summary>
/// <param name="Seq">The frame's position in its turn.</param>
/// <param name="Event">The SSE event name, which is also the in-band <c>type</c>.</param>
/// <param name="Json">The frame's data, compact JSON on one line.</param>
/// <param name="AudioBytes">The base64 characters of audio the frame holds; 0 for a frame that holds none.</param>
internal sealed record LoggedFrame(long Seq, string Event, string Json, int AudioBytes = 0);

/// <summary>What reading a turn's log from a position found.</summary>
/// <param name="Frames">Every held frame after the position, in order.</param>
/// <param name="GapFirstSeq">
/// The oldest frame the log still holds, when the position is older than that and frames between were
/// dropped; null when nothing was missed.
/// </param>
/// <param name="Finished">Whether the turn has ended. With <paramref name="Frames"/> read to the end, nothing more will come.</param>
/// <param name="Changed">Completes when the log grows or the turn ends after this read.</param>
internal readonly record struct LogRead(
    IReadOnlyList<LoggedFrame> Frames, long? GapFirstSeq, bool Finished, Task Changed);

/// <summary>Where a tool call stands.</summary>
internal enum CallState
{
    /// <summary>Sent to the plugin and not answered.</summary>
    Pending,

    /// <summary>The plugin answered.</summary>
    Answered,

    /// <summary>No answer or progress arrived within the call's timeout and the model was told so.</summary>
    TimedOut,

    /// <summary>The turn ended while the call was waiting.</summary>
    Cancelled,
}

/// <summary>What posting an answer or progress to a call came to.</summary>
internal enum CallOutcome
{
    Accepted,

    /// <summary>The turn has no such call.</summary>
    Unknown,

    /// <summary>The call is no longer waiting: it was answered, timed out or its turn ended.</summary>
    Closed,
}

/// <summary>
/// A numbered log of SSE frames that a reader follows from a position: a turn's, or a person's events.
/// <see cref="TurnStream"/> writes any of them.
/// </summary>
internal interface IFrameLog
{
    /// <summary>Registers a reader; disposing it detaches.</summary>
    IDisposable Attach();

    /// <summary>The frames after <paramref name="after"/>, with a gap when some were dropped.</summary>
    LogRead Read(long after);

    /// <summary>The seq of the latest frame, or 0 when there is none.</summary>
    long LastSeq { get; }
}

/// <summary>A call the model made to one of the plugin's tools, waiting for the plugin's answer.</summary>
internal sealed class ToolCall(string id, string tool, JsonElement arguments, TimeSpan timeout, bool verifies = false)
{
    public string Id { get; } = id;

    /// <summary>Whether the call is a <c>verify.called</c> ask rather than a call of one of the plugin's tools.</summary>
    public bool Verifies { get; } = verifies;
    public string Tool { get; } = tool;
    public JsonElement Arguments { get; } = arguments;

    /// <summary>How long the call may go without an answer or progress.</summary>
    public TimeSpan Timeout { get; } = timeout;

    public TaskCompletionSource<ToolOutput> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CallState State { get; set; } = CallState.Pending;

    /// <summary>When the call was sent or last reported progress, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    public long LastActivityMs { get; set; } = Environment.TickCount64;

    public long IdleMs => Environment.TickCount64 - LastActivityMs;
}

/// <summary>
/// One turn: its frames, the calls it is waiting on, and who is listening.
/// </summary>
/// <remarks>
/// <para>
/// <b>The log is the stream.</b> Every frame is numbered and kept, up to the configured bound, and each
/// listener reads the log from a position of its own. A listener that attaches late, reattaches after a
/// drop, or reads slowly is served from the same frames, and none of them can hold the turn up. The
/// first listener attaches before the turn writes anything it has not already logged, so it misses
/// nothing.
/// </para>
/// <para>
/// <b>Listeners keep the turn alive.</b> A running turn with none is cancelled once the disconnect
/// grace passes; attaching again within it keeps the turn.
/// </para>
/// </remarks>
internal sealed class HarnessTurn : IFrameLog, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<LoggedFrame> _log = [];
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly HarnessOptions _options;
    private readonly ILogger _logger;

    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextSeq = 1;
    private bool _finished;
    private bool _terminal;
    private int _listeners;
    private int _staged;
    private long _audioBytes;
    private CancellationTokenSource? _grace;

    public HarnessTurn(string id, string plugin, TurnRequest request, RegisteredProfile profile, HarnessOptions options, ILogger logger)
    {
        Id = id;
        Plugin = plugin;
        Request = request;
        Profile = profile;
        ConversationKey = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        _options = options;
        _logger = logger;
    }

    public string Id { get; }

    /// <summary>When the turn was opened.</summary>
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>The turn directly ahead of this one in its conversation when it was opened; null if none was.</summary>
    public string? QueuedBehind { get; set; }

    /// <summary>How many turns of the conversation were ahead of this one when it was opened.</summary>
    public int Ahead { get; set; }

    /// <summary>Whether the turn has the conversation: it is being answered, not waiting behind another.</summary>
    public volatile bool Running;

    /// <summary>How the turn ended (<see cref="TurnEndOutcomes"/>); null while it has not.</summary>
    public string? Outcome { get; private set; }

    public string Plugin { get; }

    public TurnRequest Request { get; }

    /// <summary>The key the turn's conversation is filed under: the person's scope and the plugin's conversation id.</summary>
    public string ConversationKey { get; }

    public RegisteredProfile Profile { get; }

    /// <summary>The files the message carries, claimed for its conversation when it was admitted, in the order attached.</summary>
    public IReadOnlyList<StoredAttachment> Attachments { get; init; } = [];

    /// <summary>Cancelled when the turn is to stop: asked for, or abandoned by every listener.</summary>
    public CancellationToken Token => _cts.Token;

    public bool CancelRequested => _cts.IsCancellationRequested;

    public bool Finished
    {
        get { lock (_gate) return _finished; }
    }

    /// <summary>The base64 bytes of audio the turn's log holds now.</summary>
    public long AudioBytes
    {
        get { lock (_gate) return _audioBytes; }
    }

    public int Listeners
    {
        get { lock (_gate) return _listeners; }
    }

    /// <summary>How many proposals the turn's tools have left waiting on the person.</summary>
    public int Staged
    {
        get { lock (_gate) return _staged; }
    }

    // ---- the log ------------------------------------------------------------------------------

    /// <summary>
    /// Numbers <paramref name="frame"/>, adds it to the log and wakes the listeners. Returns the number,
    /// or 0 when nothing more is accepted: the turn has ended, or a terminal frame (<c>turn.final</c> or
    /// <c>turn.error</c>) was already written, which makes the first terminal frame the only one.
    /// </summary>
    public long Publish(HarnessFrame frame)
    {
        lock (_gate)
        {
            if (_finished || _terminal)
                return 0;

            _terminal = frame is TurnFinalFrame or TurnErrorFrame;
            if (_terminal)
                Outcome = frame is TurnErrorFrame { Code: "cancelled" } ? TurnEndOutcomes.Cancelled
                    : frame is TurnErrorFrame ? TurnEndOutcomes.Error
                    : TurnEndOutcomes.Ok;
            frame.Seq = _nextSeq++;
            var json = JsonSerializer.Serialize(frame, frame.GetType(), AgentContractsJsonContext.Default);
            var audio = frame is AudioDeltaFrame spoken ? spoken.Data.Length : 0;
            _audioBytes += audio;
            _log.Add(new LoggedFrame(frame.Seq, frame.Type, json, audio));
            while (_log.Count > Math.Max(1, _options.MaxLogFrames))
            {
                _audioBytes -= _log[0].AudioBytes;
                _log.RemoveAt(0);
            }

            Wake();
            return frame.Seq;
        }
    }

    /// <summary>The frames after <paramref name="after"/>.</summary>
    public LogRead Read(long after)
    {
        lock (_gate)
        {
            var first = _log.Count > 0 ? _log[0].Seq : _nextSeq;
            long? gap = after + 1 < first ? first : null;
            var start = (int)Math.Clamp(after + 1 - first, 0, _log.Count);
            return new LogRead(_log.GetRange(start, _log.Count - start), gap, _finished, _changed.Task);
        }
    }

    /// <summary>The seq of the latest frame, or 0 when there is none.</summary>
    public long LastSeq
    {
        get { lock (_gate) return _nextSeq - 1; }
    }

    // Called under the lock.
    private void Wake()
    {
        var woken = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        woken.TrySetResult();
    }

    // ---- listeners ----------------------------------------------------------------------------

    /// <summary>Registers a listener and holds the turn open for as long as it is not disposed.</summary>
    public IDisposable Attach()
    {
        lock (_gate)
        {
            _listeners++;
            DisarmGrace();
        }

        return new Listener(this);
    }

    /// <summary>Starts the clock on a turn nobody has attached to yet.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_listeners == 0 && !_finished)
                ArmGrace();
        }
    }

    private void Detach()
    {
        lock (_gate)
        {
            _listeners--;
            if (_listeners == 0 && !_finished)
                ArmGrace();
        }
    }

    // Called under the lock.
    private void ArmGrace()
    {
        DisarmGrace();
        var grace = new CancellationTokenSource();
        _grace = grace;
        _ = ExpireGraceAsync(grace);
    }

    // Called under the lock.
    private void DisarmGrace()
    {
        var grace = _grace;
        _grace = null;
        grace?.Cancel();
    }

    private async Task ExpireGraceAsync(CancellationTokenSource grace)
    {
        try
        {
            await Task.Delay(_options.DisconnectGrace, grace.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_grace, grace) || _listeners > 0 || _finished)
                return;
            _grace = null;
        }

        _logger.LogInformation("Turn {Turn} of {Plugin} has had no listener for {Grace}; cancelling it", Id, Plugin, _options.DisconnectGrace);
        Cancel();
    }

    private sealed class Listener(HarnessTurn turn) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                turn.Detach();
        }
    }

    // ---- ending -------------------------------------------------------------------------------

    /// <summary>Asks the turn to stop. Idempotent.</summary>
    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Closes the log: no frame is accepted after this, and the listeners are woken to finish.</summary>
    public void Finish()
    {
        List<ToolCall> waiting;
        lock (_gate)
        {
            if (_finished)
                return;
            _finished = true;
            DisarmGrace();
            waiting = [.. _calls.Values.Where(c => c.State == CallState.Pending)];
            foreach (var call in waiting)
                call.State = CallState.Cancelled;
            Wake();
        }

        foreach (var call in waiting)
            call.Result.TrySetCanceled();
    }

    public void Dispose()
    {
        lock (_gate)
            DisarmGrace();
        _cts.Dispose();
    }

    // ---- tool calls ---------------------------------------------------------------------------

    /// <summary>
    /// Registers a call to a plugin's tool and sends it to the plugin as a <c>tool.called</c> frame. A call
    /// that delivers <paramref name="resume"/> carries the person's answers and what the tool kept when it asked.
    /// </summary>
    public ToolCall OpenCall(string callId, string tool, JsonElement arguments, TimeSpan timeout, ToolResume? resume = null)
    {
        var call = new ToolCall(callId, tool, arguments, timeout);
        lock (_gate)
            _calls[callId] = call;

        Publish(new ToolCalledFrame
        {
            CallId = callId,
            Tool = tool,
            Arguments = arguments,
            Answers = resume?.Answers,
            Resume = resume?.Payload,
        });
        return call;
    }

    /// <summary>
    /// Registers an ask of the plugin's verification hook and sends it as a <c>verify.called</c> frame. Its
    /// answer comes on the route a tool's does.
    /// </summary>
    public ToolCall OpenVerify(TurnVerification asked, TimeSpan timeout)
    {
        var callId = "verify_" + Guid.NewGuid().ToString("N");
        var call = new ToolCall(callId, ReservedVerify, default, timeout, verifies: true);
        lock (_gate)
            _calls[callId] = call;

        Publish(new VerifyCalledFrame
        {
            CallId = callId,
            Calls =
            [
                .. asked.Calls.Select(c => new VerifiedCall
                {
                    CallId = c.CallId ?? "",
                    Tool = c.Name.Name,
                    Arguments = c.Arguments,
                    IsError = c.IsError,
                }),
            ],
            Reply = asked.Reply,
            Attempt = asked.Attempt,
        });
        return call;
    }

    /// <summary>The name a verification ask goes by where a tool's name would stand.</summary>
    internal const string ReservedVerify = "pre_verify";

    /// <summary>The tool the call named, or null when the turn has no such call.</summary>
    public string? ToolOf(string callId)
    {
        lock (_gate)
            return _calls.TryGetValue(callId, out var call) ? call.Tool : null;
    }

    /// <summary>
    /// Takes the plugin's answer to a call. A proposal it carries is counted before the model reads the
    /// answer, so the reply review that follows knows the turn left something waiting.
    /// </summary>
    public CallOutcome Answer(string callId, ToolResultPost post)
    {
        ToolCall call;
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out call!))
                return CallOutcome.Unknown;
            if (call.State != CallState.Pending)
                return CallOutcome.Closed;
            call.State = CallState.Answered;
            // A change is already done and waits on nobody; only a proposal leaves the person something to confirm.
            if (post.Pending is { IsChange: false } && post.Ask is null && !call.Verifies)
                _staged++;
        }

        // A verification answer is a note for the model and nothing more.
        if (call.Verifies)
        {
            call.Result.TrySetResult(new ToolOutput(post.Text ?? "", IsError: post.IsError));
            return CallOutcome.Accepted;
        }

        var pending = PendingOf(post.Pending);
        call.Result.TrySetResult(post.Ask is { } ask && !post.IsError
            ? Asked(callId, call.Tool, post, ask)
            : new ToolOutput(
                ToolHeadline.Lead(post.Text ?? "", post.IsError, pending),
                post.Card, post.IsError, post.Terminate, post.DurationMs, pending,
                Outcome: string.IsNullOrWhiteSpace(post.Outcome) ? null : post.Outcome.Trim()));
        return CallOutcome.Accepted;
    }

    // A tool's question is sent to the person as the question frame ask_question sends, within the same
    // bounds, and ends the turn; the model reads that the question was put. What the tool needs to finish
    // is recorded with the call, to go back to the tool with the answers.
    private ToolOutput Asked(string callId, string tool, ToolResultPost post, ToolAsk ask)
    {
        var questions = ask.Questions ?? [];
        var problems = QuestionTool.Check(questions);
        if (problems.Count > 0)
            return ToolOutput.Failure(
                $"The {tool} tool's question was not sent: {string.Join("; ", problems)}.");

        if (Publish(new QuestionFrame { CallId = callId, Questions = questions }) == 0)
            return ToolOutput.Failure($"The {tool} tool's question could not reach the person; the turn has ended.");

        return new ToolOutput(
            QuestionTool.AskedByTool(tool, questions), post.Card, Terminate: true, DurationMs: post.DurationMs,
            EndsTurn: true, Outcome: string.IsNullOrWhiteSpace(post.Outcome) ? null : post.Outcome.Trim(),
            Question: new ToolQuestion(ask.Resume, Asks: true));
    }

    /// <summary>The loop's form of a descriptor a plugin posted.</summary>
    internal static Llm.Models.PendingConfirmation? PendingOf(Agent.Contracts.PendingConfirmation? pending) =>
        pending is null
            ? null
            : new Llm.Models.PendingConfirmation(
                pending.Handle, pending.Verb, pending.Subject, pending.Target ?? "", pending.Summary ?? "", pending.ExpiresAt,
                Kind: pending.Kind,
                Edits: pending.Edits is { Count: > 0 } edits
                    ? [.. edits.Select(e => new Llm.Models.ChangeEdit(e.Path, e.Before ?? "", e.After ?? "", e.StartLine))]
                    : null,
                Payload: pending.Payload);

    /// <summary>Takes a progress report on a call, which restarts the call's idle clock.</summary>
    public CallOutcome Progress(string callId, string text)
    {
        ToolCall call;
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out call!))
                return CallOutcome.Unknown;
            if (call.State != CallState.Pending)
                return CallOutcome.Closed;
            call.LastActivityMs = Environment.TickCount64;
        }

        Publish(new ToolProgressFrame { CallId = callId, Tool = call.Tool, Text = text ?? "" });
        return CallOutcome.Accepted;
    }

    /// <summary>Marks a call timed out, unless an answer got there first.</summary>
    public bool TryTimeout(ToolCall call)
    {
        lock (_gate)
        {
            if (call.State != CallState.Pending)
                return false;
            call.State = CallState.TimedOut;
            return true;
        }
    }

    /// <summary>Marks a call whose wait was abandoned (the turn was cancelled) as cancelled.</summary>
    public void Abandon(ToolCall call)
    {
        lock (_gate)
        {
            if (call.State == CallState.Pending)
                call.State = CallState.Cancelled;
        }
    }

    /// <summary>The calls waiting on the plugin, oldest first.</summary>
    public PendingToolCalls Pending()
    {
        lock (_gate)
        {
            return new PendingToolCalls
            {
                Calls =
                [
                    .. _calls.Values
                        .Where(c => c.State == CallState.Pending && !c.Verifies)
                        .Select(c => new PendingToolCall
                        {
                            CallId = c.Id,
                            Tool = c.Tool,
                            Arguments = c.Arguments,
                            SecondsRemaining = (int)Math.Max(0, Math.Ceiling((c.Timeout.TotalMilliseconds - c.IdleMs) / 1000)),
                        }),
                ],
            };
        }
    }
}
