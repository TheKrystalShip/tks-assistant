using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>One frame as the log holds it: as it was published, and already written as the SSE event it is sent as.</summary>
/// <param name="Seq">The frame's position in its log.</param>
/// <param name="Frame">The frame, which nothing changes once it is published.</param>
/// <param name="Json">The frame's data, compact JSON on one line.</param>
/// <param name="AudioBytes">The base64 characters of audio the frame holds; 0 for a frame that holds none.</param>
internal sealed record LoggedFrame(long Seq, HarnessFrame Frame, string Json, int AudioBytes = 0)
{
    /// <summary>The SSE event name, which is also the in-band <c>type</c>.</summary>
    public string Event => Frame.Type;
}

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

/// <summary>
/// What a provisional turn waits on: a turn a voice session opened on the speech daemon's verdict, which the person may
/// still go on speaking into. Until it is settled the turn's calls that change something wait, unseen by the model.
/// </summary>
internal sealed class ProvisionalGate
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether the turn was settled: what waited on it may run.</summary>
    public bool IsSettled => _settled.Task.IsCompleted;

    /// <summary>Completes when the turn is settled.</summary>
    public Task Settled => _settled.Task;

    /// <summary>Makes the turn final and releases what waited.</summary>
    public void Settle() => _settled.TrySetResult();
}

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

/// <summary>An ask a reply settled: the reply it got, the person's words with a rejection, and the surface it came from.</summary>
internal sealed record SettledAsk(PermissionRequest Request, string Reply, string? Message, string? Source, DateTimeOffset? RepliedAt = null);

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
    /// <summary>
    /// Registers a reader; disposing it detaches. A person's surface follows the log; a reader that only watches it
    /// does not (<paramref name="surface"/> false).
    /// </summary>
    IDisposable Attach(bool surface = true);

    /// <summary>The frames after <paramref name="after"/>, with a gap when some were dropped.</summary>
    LogRead Read(long after);

    /// <summary>The seq of the latest frame, or 0 when there is none.</summary>
    long LastSeq { get; }
}

/// <summary>A call the model made to one of the agent's tools, waiting for its answer.</summary>
internal sealed class ToolCall(string id, string tool, JsonElement arguments, TimeSpan timeout)
{
    public string Id { get; } = id;
    public string Tool { get; } = tool;
    public JsonElement Arguments { get; } = arguments;

    /// <summary>How long the call may go without an answer or progress.</summary>
    public TimeSpan Timeout { get; } = timeout;

    public TaskCompletionSource<ToolOutput> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CallState State { get; set; } = CallState.Pending;

    /// <summary>When the call was sent or last reported progress, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    public long LastActivityMs { get; set; } = Environment.TickCount64;

    /// <summary>Whether the call waits on the person's answer to its ask, which its timeout does not count.</summary>
    public bool Asking { get; set; }

    /// <summary>How long the call has gone without an answer, progress or an ask settling; 0 while it asks.</summary>
    public long IdleMs => Asking ? 0 : Environment.TickCount64 - LastActivityMs;

    /// <summary>What the call asked the person and how they answered; null when it asked nobody.</summary>
    public Llm.Models.ToolPermission? Permission { get; set; }

    /// <summary>What the model reads in place of the plugin's answer: a rule denied the call, or the person rejected it.</summary>
    public string? Refusal { get; set; }

    /// <summary>Whether <see cref="Refusal"/> ends the turn: a rejection the person wrote nothing with.</summary>
    public bool RefusalEndsTurn { get; set; }

    /// <summary>Whether <see cref="Refusal"/> has the model answer with its tools disabled: a call the person already said no to.</summary>
    public bool RefusalCloses { get; set; }

    /// <summary>The pictures the call shows the model for the rest of the turn, set before its answer: a file tool's read of a picture.</summary>
    public IReadOnlyList<Llm.Models.LlmImage>? Pictures { get; set; }
}

/// <summary>An ask a call put to the person, waiting or answered.</summary>
internal sealed class PendingAsk(PermissionRequest request)
{
    public PermissionRequest Request { get; } = request;

    /// <summary>Whether only the person answers it: no rule saved while it waits settles it.</summary>
    public bool EveryTime { get; init; }

    /// <summary>Completes with the reply once the ask is answered or its turn ends, which settles it as a rejection.</summary>
    public TaskCompletionSource<SettledAsk> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One of <see cref="PermissionReplies"/>; null while it waits.</summary>
    public string? Reply { get; set; }

    public string? Message { get; set; }
}

/// <summary>What answering an ask came to.</summary>
internal enum ReplyOutcome
{
    Accepted,

    /// <summary>The turn has no such ask.</summary>
    Unknown,

    /// <summary>The ask was already answered.</summary>
    Replied,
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
/// <b>A turn outlives its readers.</b> It runs to its end whoever reads it, and only a stop ends it early: its
/// person's, or the harness shutting down. Whether a person follows it, through a surface reading the turn or their
/// event stream, decides what exists only for a reader (speech) and whether the loop guard's hard stops apply.
/// </para>
/// </remarks>
internal sealed class HarnessTurn : IFrameLog, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<LoggedFrame> _log = [];
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingAsk> _asks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingOpen> _opens = new(StringComparer.Ordinal);

    // The signatures of the calls the person said no to in this turn; read and written under the lock.
    private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly HarnessOptions _options;
    private readonly ILogger _logger;

    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextSeq = 1;
    private bool _finished;
    private bool _terminal;
    private int _listeners;
    private int _surfaces;
    private long _audioBytes;
    private readonly TimeProvider _clock;

    public HarnessTurn(string id, string plugin, TurnRequest request, RegisteredProfile profile, HarnessOptions options, ILogger logger, TimeProvider clock)
    {
        Id = id;
        StartedAt = clock.GetUtcNow();
        BeganAt = StartedAt;
        Plugin = plugin;
        Request = request;
        Profile = profile;
        ConversationKey = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        _options = options;
        _logger = logger;
        _clock = clock;
    }

    public string Id { get; }

    /// <summary>When the turn was opened.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>When the turn first began: <see cref="StartedAt"/>, or, for one picked up after a restart, when its first run did.</summary>
    public DateTimeOffset BeganAt { get; set; }

    /// <summary>The turn directly ahead of this one in its conversation when it was opened; null if none was.</summary>
    public string? QueuedBehind { get; set; }

    /// <summary>How many turns of the conversation were ahead of this one when it was opened.</summary>
    public int Ahead { get; set; }

    /// <summary>Whether the turn has the conversation: it is being answered, not waiting behind another.</summary>
    public volatile bool Running;

    /// <summary>
    /// Whether the turn takes no more steered messages: it found its inbox empty as it wrote its reply, or it ended. A
    /// message sent after this is the next turn's.
    /// </summary>
    public volatile bool InputClosed;

    /// <summary>Called once, before the turn's terminal frame is written, to close it to input.</summary>
    public Action? ClosingInput { get; init; }

    /// <summary>How the turn ended (<see cref="TurnEndOutcomes"/>); null while it has not.</summary>
    public string? Outcome { get; private set; }

    public string Plugin { get; }

    public TurnRequest Request { get; }

    /// <summary>The key the turn's conversation is filed under: the person's scope and the plugin's conversation id.</summary>
    public string ConversationKey { get; }

    public RegisteredProfile Profile { get; }

    /// <summary>What the turn asked the model with, once it has; the memory review asks with the same prompt, tools and history.</summary>
    public AgentTurn? ReviewBasis { get; set; }

    /// <summary>The files the message carries, claimed for its conversation when it was admitted, in the order attached.</summary>
    public IReadOnlyList<StoredAttachment> Attachments { get; init; } = [];

    /// <summary>Cancelled when the turn is to stop: its person asked, or the harness is shutting down.</summary>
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

    /// <summary>Hears what the turn asks of the app that embeds the harness.</summary>
    public Action<HarnessTurn, HostCall> AsksHost { get; init; } = static (_, _) => { };

    /// <summary>Whether the person's event stream has a reader; set by the manager, never by default.</summary>
    public Func<bool> PersonFollows { get; init; } = static () => false;

    /// <summary>
    /// Whether a person follows the turn now: a surface reads its log, or one of theirs reads their event stream. A
    /// reader that only watches is not a person following it.
    /// </summary>
    public bool Followed
    {
        get
        {
            lock (_gate)
                if (_surfaces > 0)
                    return true;
            return PersonFollows();
        }
    }

    /// <summary>
    /// Whether a person started the turn: one opened by a person's message is, and keeps their rules after they
    /// leave. A turn nobody started runs unattended until it ends, whoever opens the conversation meanwhile: its asks
    /// are evaluated against the profile's unattended set as well, and what the set leaves to the person asks them.
    /// </summary>
    public bool Attended { get; set; } = true;

    /// <summary>What started the turn when it was not the person: a monitor's wake. Null on a person's message.</summary>
    public InputSource? Source { get; init; }

    /// <summary>
    /// Whether the turn tells what came of work a tool of the conversation began. It is unattended, but it goes on with what the
    /// person asked for: the profile's unattended set does not bind it, and its end is told to nobody away, since the product
    /// that did the work tells the person itself.
    /// </summary>
    public bool FromWork { get; set; }

    /// <summary>The message the turn answers, by which what it tells of followed work is known: a turn picked up again answers its first.</summary>
    public string AnswersMessage { get; set; } = "";

    /// <summary>
    /// Set when a voice session opened the turn on a verdict the person may still go on from: the turn's calls to tools that
    /// change something wait on it. Null for every other turn.
    /// </summary>
    public ProvisionalGate? Provisional { get; init; }

    /// <summary>Whether the turn has shown anything: it wrote text, or a call of its finished.</summary>
    public bool Shown
    {
        get { lock (_gate) return _shown; }
    }

    private bool _shown;

    /// <summary>How many model calls of the turn have ended.</summary>
    public int StepsEnded { get; private set; }

    /// <summary>What the turn's error frame said; null while it runs or when it did not fail.</summary>
    public string? FailedWith { get; private set; }

    /// <summary>The reply the turn ended with; null while it runs or when it ended without one.</summary>
    public string? FinalText { get; private set; }

    /// <summary>
    /// Which limit ended the turn before its work was done, one of <see cref="Llm.Models.TurnLimits"/>; null when none did.
    /// Such a turn ended with a reply, and its <see cref="Outcome"/> is <c>ok</c>. It is known once the end is published.
    /// </summary>
    public string? Limit { get; set; }

    /// <summary>With the limit <see cref="Llm.Models.TurnLimits.Steps"/>: how many steps the turn took.</summary>
    public int? StepsTaken { get; set; }

    // ---- the log ------------------------------------------------------------------------------

    /// <summary>
    /// Numbers <paramref name="frame"/>, adds it to the log and wakes the listeners. Returns the number,
    /// or 0 when nothing more is accepted: the turn has ended, or a terminal frame (<c>turn.final</c> or
    /// <c>turn.error</c>) was already written, which makes the first terminal frame the only one.
    /// </summary>
    public long Publish(HarnessFrame frame)
    {
        // Input closes before the end is written, so whoever reads the end finds what the turn left queued.
        if (frame is TurnFinalFrame or TurnErrorFrame && !InputClosed)
            ClosingInput?.Invoke();

        lock (_gate)
        {
            if (_finished || _terminal)
                return 0;

            _terminal = frame is TurnFinalFrame or TurnErrorFrame;
            if (_terminal)
                Outcome = frame is TurnErrorFrame { Code: "cancelled" } ? TurnEndOutcomes.Cancelled
                    : frame is TurnErrorFrame { Code: "interrupted" } ? TurnEndOutcomes.Interrupted
                    : frame is TurnErrorFrame ? TurnEndOutcomes.Error
                    : TurnEndOutcomes.Ok;
            if (frame is TurnFinalFrame final)
                FinalText = final.Text;
            if (frame is TurnErrorFrame failed)
                FailedWith = failed.Message;
            if (frame is StepEndedFrame)
                StepsEnded++;
            if (frame is TextDeltaFrame { Text: var written } && !string.IsNullOrWhiteSpace(written) || frame is ToolSuccessFrame or ToolFailedFrame)
                _shown = true;
            frame.Seq = _nextSeq++;
            var json = JsonSerializer.Serialize(frame, frame.GetType(), AgentContractsJsonContext.Default);
            var audio = frame is AudioDeltaFrame spoken ? spoken.Data.Length : 0;
            _audioBytes += audio;
            _log.Add(new LoggedFrame(frame.Seq, frame, json, audio));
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

    /// <summary>Registers a listener until it is disposed; a surface's counts as a person following the turn.</summary>
    public IDisposable Attach(bool surface = true)
    {
        lock (_gate)
        {
            _listeners++;
            if (surface)
                _surfaces++;
        }

        return new Listener(this, surface);
    }

    private void Detach(bool surface)
    {
        lock (_gate)
        {
            _listeners--;
            if (surface)
                _surfaces--;
        }
    }

    private sealed class Listener(HarnessTurn turn, bool surface) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                turn.Detach(surface);
        }
    }

    // ---- ending -------------------------------------------------------------------------------

    /// <summary>
    /// Whether the turn was stopped because the harness is shutting down, not because its person asked. An abandoned
    /// turn that wrote steps stays unfinished (it can be resumed).
    /// </summary>
    public volatile bool Abandoned;

    /// <summary>Stops the turn because the harness is stopping.</summary>
    public void CancelAbandoned()
    {
        // A person's cancel that came first stands.
        if (!CancelRequested)
            Abandoned = true;
        Cancel();
    }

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

    /// <summary>Completes when the turn has ended and its log is closed.</summary>
    public async Task WaitFinishedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var read = Read(LastSeq);
            if (read.Finished)
                return;
            await read.Changed.WaitAsync(cancellationToken);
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
            waiting = [.. _calls.Values.Where(c => c.State == CallState.Pending)];
            foreach (var call in waiting)
                call.State = CallState.Cancelled;
            foreach (var ask in _asks.Values.Where(a => a.Reply is null))
            {
                ask.Reply = PermissionReplies.Reject;
                ask.Settled.TrySetResult(new SettledAsk(ask.Request, PermissionReplies.Reject, null, null));
            }

            foreach (var open in _opens.Values)
                open.Answer.TrySetResult(null);

            Wake();
        }

        foreach (var call in waiting)
            call.Result.TrySetCanceled();
    }

    public void Dispose() => _cts.Dispose();

    // ---- tool calls ---------------------------------------------------------------------------

    /// <summary>
    /// Registers a call to a tool of the agent. A call an in-process host runs is announced as a <c>tool.called</c>
    /// frame, which carries the person's answers and what the tool kept when it asked when the call delivers
    /// <paramref name="resume"/>; a call the harness runs itself over MCP is not announced
    /// (<paramref name="announce"/> false).
    /// </summary>
    public ToolCall OpenCall(
        string callId, string tool, JsonElement arguments, TimeSpan timeout, ToolResume? resume = null, bool announce = true)
    {
        var call = new ToolCall(callId, tool, arguments, timeout);
        lock (_gate)
            _calls[callId] = call;

        if (announce)
        {
            Publish(new ToolCalledFrame
            {
                CallId = callId,
                Tool = tool,
                Arguments = arguments,
                Answers = resume?.Answers,
                Resume = resume?.Payload,
            });
            AsksHost(this, new HostCall(Id, callId, tool, arguments, resume?.Answers, resume?.Payload));
        }

        return call;
    }

    /// <summary>The tool the call named, or null when the turn has no such call.</summary>
    public string? ToolOf(string callId)
    {
        lock (_gate)
            return _calls.TryGetValue(callId, out var call) ? call.Tool : null;
    }

    /// <summary>
    /// Takes the plugin's answer to a call. A call a rule denied or the person rejected is answered with what
    /// the harness says of it, whatever the plugin wrote; what the call asked rides with it into the record.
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
        }

        if (call.Refusal is { } refusal)
        {
            call.Result.TrySetResult(new ToolOutput(
                ToolHeadline.Lead(refusal, isError: true, pending: null), IsError: true, DurationMs: post.DurationMs,
                EndsTurn: call.RefusalEndsTurn, Permission: call.Permission, Closes: call.RefusalCloses));
            return CallOutcome.Accepted;
        }

        var pending = PendingOf(post.Pending);
        call.Result.TrySetResult(post.Ask is { } ask && !post.IsError
            ? Asked(callId, call.Tool, post, ask) with { Permission = call.Permission }
            : new ToolOutput(
                ToolHeadline.Lead(post.Text ?? "", post.IsError, pending),
                post.Card, post.IsError, post.Terminate, post.DurationMs, pending,
                Outcome: string.IsNullOrWhiteSpace(post.Outcome) ? null : post.Outcome.Trim(),
                Images: post.IsError ? null : call.Pictures,
                Permission: call.Permission,
                Refused: post.IsError && post.Refused));
        return CallOutcome.Accepted;
    }

    // ---- private entries ----------------------------------------------------------------------

    /// <summary>
    /// Asks the host to open the private entry <paramref name="key"/> for the call <paramref name="callId"/>: a
    /// <c>memory.open</c> frame, answered by <see cref="Open"/>. Null when the turn ends, or is cancelled, before an answer.
    /// </summary>
    public async Task<MemoryOpening?> OpenPrivateAsync(string callId, string key, string summary, CancellationToken cancellationToken)
    {
        var open = new PendingOpen();
        lock (_gate)
        {
            if (_finished || _opens.ContainsKey(callId))
                return null;
            _opens[callId] = open;
        }

        if (Publish(new MemoryOpenFrame { CallId = callId, Key = key, Summary = summary }) == 0)
            open.Answer.TrySetResult(null);
        else
            AsksHost(this, new HostCall(Id, callId, Open: new PrivateEntry(key, summary)));
        await using var cancelled = cancellationToken.Register(() => open.Answer.TrySetResult(null));
        return await open.Answer.Task;
    }

    /// <summary>The host's answer to the <c>memory.open</c> of the call <paramref name="callId"/>.</summary>
    public CallOutcome Open(string callId, MemoryOpening opening)
    {
        lock (_gate)
        {
            if (!_opens.TryGetValue(callId, out var open))
                return CallOutcome.Unknown;
            return open.Answer.TrySetResult(opening) ? CallOutcome.Accepted : CallOutcome.Closed;
        }
    }

    private sealed class PendingOpen
    {
        public TaskCompletionSource<MemoryOpening?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // ---- asks ---------------------------------------------------------------------------------

    /// <summary>
    /// Evaluates a running call's ask against the profile's rules, the person's
    /// <paramref name="approvals"/>, on a turn nobody started the unattended set, and last the conversation's own
    /// rules (<paramref name="here"/>), which only allow. A call they allow only because of the conversation's rules
    /// is recorded as allowed here. An ask they leave to the person is sent as <c>permission.asked</c> and returned;
    /// the call then waits on it without its timeout running.
    /// </summary>
    public (CallOutcome Outcome, PermissionDecision? Decision, PermissionRequest? Asked) Ask(
        string callId, PermissionAskPost post, IReadOnlyList<PermissionRule> approvals, IReadOnlyList<PermissionRule> here)
    {
        var request = new PermissionRequest
        {
            RequestId = "per_" + Guid.NewGuid().ToString("N"),
            CallId = callId,
            Permission = string.IsNullOrWhiteSpace(post.Permission) ? "" : post.Permission.Trim(),
            Patterns = [.. post.Patterns.Where(p => !string.IsNullOrEmpty(p))],
            // An ask about the tool as a whole is saved for every pattern, as OpenCode's tools save "*".
            Always = [.. (post.Always ?? (post.Patterns.Count > 0 ? post.Patterns : ["*"])).Where(p => !string.IsNullOrEmpty(p))],
            Title = post.Title.Trim(),
            Summary = string.IsNullOrWhiteSpace(post.Summary) ? null : post.Summary.Trim(),
            Edits = post.Edits is { Count: > 0 } edits ? edits : null,
            Notification = post.Notification,
            Reasked = post.Reasked,
            Rule = post.Rule,
        };

        string effect;
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call))
                return (CallOutcome.Unknown, null, null);
            if (call.State != CallState.Pending || call.Asking)
                return (CallOutcome.Closed, null, null);

            request.Tool = call.Tool;
            // A call the person already said no to in this turn is not put to them again, and the model answers them next.
            if (_rejected.Contains(Signature(call)))
            {
                call.Refusal = PermissionRules.RejectedAgain;
                call.RefusalCloses = true;
                return (CallOutcome.Accepted, new PermissionDecision { RequestId = request.RequestId, Effect = PermissionActions.Deny }, null);
            }

            if (request.Permission.Length == 0)
                request.Permission = call.Tool;
            if (request.Title.Length == 0)
                request.Title = call.Tool;

            // An "always" to such an ask would be kept as the person's word on commands they were never shown.
            if (AlwaysAskBook.Owns(request.Permission) && call.Tool != ShellTool.Name)
            {
                call.Refusal = PermissionRules.OfTheShell(request.Permission);
                return (CallOutcome.Accepted, new PermissionDecision { RequestId = request.RequestId, Effect = PermissionActions.Deny }, null);
            }

            // An ask no rule may allow goes to the person every time, whatever the rules, approvals and conversation settings say.
            var always = post.EveryTime;
            if (always)
                request.Always = [];
            var verdict = Evaluate(request.Permission, request.Patterns, approvals);
            effect = verdict.Effect == PermissionActions.Allow && always ? PermissionActions.Ask : verdict.Effect;
            if (effect == PermissionActions.Ask && !always
                && Evaluate(request.Permission, request.Patterns, approvals, here).Effect == PermissionActions.Allow)
            {
                effect = PermissionActions.Allow;
                call.Permission = Recorded(request, ToolPermission.Here, null, null, null);
            }
            else if (effect == PermissionActions.Deny)
            {
                call.Refusal = PermissionRules.Denied(verdict.Denying);
            }
            else if (effect == PermissionActions.Ask)
            {
                _asks[request.RequestId] = new PendingAsk(request) { EveryTime = always };
                call.Asking = true;
            }
        }

        var decision = new PermissionDecision { RequestId = request.RequestId, Effect = effect };
        if (effect != PermissionActions.Ask)
            return (CallOutcome.Accepted, decision, null);

        Publish(new PermissionAskedFrame { Request = request });
        return (CallOutcome.Accepted, decision, request);
    }

    /// <summary>The reply to the ask <paramref name="requestId"/>, once it is answered; a turn that ends first rejects it.</summary>
    public Task<SettledAsk>? ReplyTo(string requestId)
    {
        lock (_gate)
            return _asks.TryGetValue(requestId, out var ask) ? ask.Settled.Task : null;
    }

    /// <summary>Whether the turn put the ask <paramref name="requestId"/>, answered or not.</summary>
    public bool HasAsk(string requestId)
    {
        lock (_gate)
            return _asks.ContainsKey(requestId);
    }

    /// <summary>The asks of the turn still waiting on the person, oldest first.</summary>
    public IReadOnlyList<PermissionRequest> WaitingAsks()
    {
        lock (_gate)
            return [.. _asks.Values.Where(a => a.Reply is null).Select(a => a.Request)];
    }

    /// <summary>
    /// Takes the person's answer to an ask. A rejection rejects every other ask the turn waits on, as OpenCode's
    /// does, and the model reads OpenCode's words in place of each call's result. Returns the asks it settled,
    /// each with the reply it got and the person's words with a rejection, for the person's other surfaces.
    /// </summary>
    public (ReplyOutcome Outcome, IReadOnlyList<SettledAsk> Settled) Reply(
        string requestId, string reply, string? message, string? source = null)
    {
        var settled = new List<SettledAsk>();
        lock (_gate)
        {
            if (!_asks.TryGetValue(requestId, out var ask))
                return (ReplyOutcome.Unknown, []);
            if (ask.Reply is not null || _finished)
                return (ReplyOutcome.Replied, []);

            var feedback = reply == PermissionReplies.Reject && !string.IsNullOrWhiteSpace(message) ? message.Trim() : null;
            var at = _clock.GetUtcNow();
            Settle(ask, reply, feedback, source, at);
            settled.Add(new SettledAsk(ask.Request, reply, feedback, source, at));
            if (reply == PermissionReplies.Reject)
                foreach (var other in _asks.Values.Where(a => a.Reply is null).ToList())
                {
                    Settle(other, PermissionReplies.Reject, null, source, at);
                    settled.Add(new SettledAsk(other.Request, PermissionReplies.Reject, null, source, at));
                }
        }

        foreach (var answered in settled)
            Publish(new PermissionRepliedFrame
            {
                RequestId = answered.Request.RequestId,
                CallId = answered.Request.CallId,
                Reply = answered.Reply,
                Message = answered.Message,
                Source = answered.Source,
                RepliedAt = answered.RepliedAt,
            });
        return (ReplyOutcome.Accepted, settled);
    }

    /// <summary>
    /// Answers <c>once</c> every waiting ask the rules now allow, as OpenCode settles the other asks an
    /// <c>always</c> covers. Returns those it settled.
    /// </summary>
    public IReadOnlyList<PermissionRequest> SettleAllowed(IReadOnlyList<PermissionRule> approvals, IReadOnlyList<PermissionRule> here)
    {
        List<PermissionRequest> allowed;
        lock (_gate)
        {
            allowed = [.. _asks.Values
                .Where(a => a.Reply is null
                            && !a.EveryTime
                            && Evaluate(a.Request.Permission, a.Request.Patterns, approvals, here).Effect == PermissionActions.Allow)
                .Select(a => a.Request)];
        }

        var settled = new List<PermissionRequest>();
        foreach (var request in allowed)
            if (Reply(request.RequestId, PermissionReplies.Once, null).Outcome == ReplyOutcome.Accepted)
                settled.Add(request);
        return settled;
    }

    // The sets an ask of this turn is evaluated against, in order: the profile's defaults, the person's saved
    // approvals, the unattended set on a turn nobody started, and the conversation's own rules. A wake for followed work goes on
    // with what the person asked for, so it runs under the rules of the turn they asked in.
    private PermissionVerdict Evaluate(
        string permission, IReadOnlyList<string> patterns, IReadOnlyList<PermissionRule> approvals,
        IReadOnlyList<PermissionRule>? here = null) =>
        PermissionRules.Evaluate(
            permission, patterns,
            Profile.Profile.Permissions, approvals, Attended || FromWork ? null : Profile.Profile.Unattended, here);

    private static Llm.Models.ToolPermission Recorded(PermissionRequest request, string reply, string? message, string? source, DateTimeOffset? repliedAt) =>
        new(request.RequestId, request.Permission, request.Patterns, request.Title, request.Summary,
            request.Edits is { Count: > 0 } edits
                ? [.. edits.Select(e => new Llm.Models.ChangeEdit(e.Path, e.Before ?? "", e.After ?? "", e.StartLine))]
                : null,
            reply, message, source, repliedAt);

    // Called under the lock.
    private void Settle(PendingAsk ask, string reply, string? message, string? source, DateTimeOffset at)
    {
        ask.Reply = reply;
        ask.Message = message;
        ask.Settled.TrySetResult(new SettledAsk(ask.Request, reply, message, source, at));
        if (!_calls.TryGetValue(ask.Request.CallId, out var call))
            return;

        call.Asking = false;
        call.LastActivityMs = Environment.TickCount64;
        call.Permission = Recorded(ask.Request, reply, message, source, at);
        if (reply == PermissionReplies.Reject)
        {
            call.Refusal = message is null ? PermissionRules.Rejected : PermissionRules.Corrected(message);
            // A line that is not to be saved takes nothing from what the person asked: the model goes on to answer it.
            call.RefusalEndsTurn = message is null && call.Tool != BaseTools.Remember;
            _rejected.Add(Signature(call));
        }
    }

    // A call's tool and arguments as the model wrote them: two calls with the same signature ask the same thing.
    private static string Signature(ToolCall call) => call.Tool + "\n" + call.Arguments.GetRawText();

    // A tool's question is sent to the person as the question frame the question tool sends, within the same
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
            Question: new ToolQuestion(ask.Resume, Asks: true, Questions: [.. questions.Select(PromptOf)]));
    }

    // What the conversation keeps of a question, to draw its card again from the history.
    private static AskedPrompt PromptOf(AskedQuestion question) =>
        new(question.Question, question.Header, [.. question.Options.Select(o => new AskedChoice(o.Label, o.Description))],
            question.Multiple, question.Custom);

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
}
