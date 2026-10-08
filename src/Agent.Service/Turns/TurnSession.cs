using System.Text;
using System.Threading.Channels;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>Where a turn stands. A queued turn has not been offered to the model yet.</summary>
public enum TurnState
{
    Queued,
    Running,
    Done,
}

/// <summary>
/// Everything a queued turn needs when its place comes up. What the caller may do is deliberately not
/// here: the host evaluates it when the turn runs, so a grant taken away while it waited takes effect on
/// it. A snapshot of permissions carried forward is how a queue launders privilege past a revocation.
/// </summary>
/// <param name="Prompt">What was asked.</param>
/// <param name="Style">
/// The shape the asking surface needs the reply in (<c>voice</c> for an answer about to be spoken), as
/// the caller sent it. Presentation only, carried because it does not change while the turn waits.
/// </param>
/// <param name="Speak">Whether the asking surface wants the reply read aloud as it is written.</param>
/// <param name="Host">What the host read from the request for itself, handed back to its runner untouched.</param>
public sealed record TurnRun(string Prompt, string? Style = null, bool Speak = false, object? Host = null);

/// <summary>
/// A consumer attached to a turn: a bounded queue of frames and a flag saying it fell behind.
/// </summary>
/// <remarks>
/// Falling behind is not corruption. The writer sees <see cref="NeedsRedraw"/>, throws away what it has
/// queued and re-attaches from the session's own state, so a consumer is never handed deltas with a hole
/// in them.
/// </remarks>
internal sealed class TurnConsumer
{
    /// <summary>Deep enough that only a genuinely stalled reader reaches it, and bounded because a reader
    /// that has stopped draining must cost a fixed amount rather than grow.</summary>
    private const int Backlog = 512;

    private readonly Channel<TurnFrame> _frames = Channel.CreateBounded<TurnFrame>(
        new BoundedChannelOptions(Backlog) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public ChannelReader<TurnFrame> Reader => _frames.Reader;

    /// <summary>Set when a frame could not be queued; cleared by the writer once it has redrawn.</summary>
    public bool NeedsRedraw { get; private set; }

    internal void Offer(TurnFrame frame)
    {
        if (!_frames.Writer.TryWrite(frame))
            NeedsRedraw = true;
    }

    /// <summary>Throw away the backlog and clear the flag — called under the session's lock, so the
    /// snapshot taken beside it cannot miss a frame written in between.</summary>
    internal void Redrawn()
    {
        while (_frames.Reader.TryRead(out _)) { }
        NeedsRedraw = false;
    }

    internal void Complete() => _frames.Writer.TryComplete();
}

/// <summary>
/// One turn, running with its own lifetime and broadcasting to every surface attached to it.
/// </summary>
/// <remarks>
/// The session — not the request that asked for it — owns the run. That is what lets the turn survive the
/// surface that started it, lets a second surface watch it, and lets any of them stop it. The frames every
/// consumer receives are produced once, by the host's runner, so two surfaces cannot be shown different
/// renderings of the same turn.
/// </remarks>
public sealed class TurnSession
{
    private readonly Lock _gate = new();
    private readonly List<TurnConsumer> _consumers = [];

    private readonly StringBuilder _text = new();
    private readonly StringBuilder _thinking = new();
    private readonly List<TurnToolState> _tools = [];
    private readonly List<object> _proposals = [];
    private DoneEvent? _done;
    private StreamErrorEvent? _error;

    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TurnSession(string turnId, AssistantCaller caller, AssistantConversation conversation, TurnRun run)
    {
        TurnId = turnId;
        Caller = caller;
        Conversation = conversation;
        Run = run;
    }

    public string TurnId { get; }

    /// <summary>Who asked. Whose turn it is to watch and to stop.</summary>
    public AssistantCaller Caller { get; }

    /// <summary>The conversation it runs against.</summary>
    public AssistantConversation Conversation { get; }

    /// <summary>The stored key the turn runs against.</summary>
    public string ConversationId => Conversation.Key;

    /// <summary>The client-facing chat id, which is what every frame names.</summary>
    public string ChatId => Conversation.ChatId ?? string.Empty;

    /// <summary>Everything needed to run this turn when its place in the queue comes up.</summary>
    public TurnRun Run { get; }

    public TurnState State { get; private set; } = TurnState.Queued;

    /// <summary>Whether a stop has been asked for. A turn that never started simply never starts.</summary>
    public bool Stopping { get; private set; }

    /// <summary>Completes when the turn is over, however it ended.</summary>
    public Task Finished => _finished.Task;

    public CancellationToken Token => _cts.Token;

    public int ConsumerCount { get { lock (_gate) { return _consumers.Count; } } }

    /// <summary>The reply as it stands, which is what a stopped turn is recorded with.</summary>
    public string TextSoFar { get { lock (_gate) { return _text.ToString(); } } }

    /// <summary>The proposals this turn made, as the host's <c>command.proposed</c> payloads.</summary>
    public IReadOnlyList<object> Proposals { get { lock (_gate) { return [.. _proposals]; } } }

    /// <summary>The <c>done</c> frame the turn ended with, or null when it did not end in one.</summary>
    public DoneEvent? Done { get { lock (_gate) { return _done; } } }

    /// <summary>The in-band failure this turn ended with, if it failed.</summary>
    public StreamErrorEvent? Error { get { lock (_gate) { return _error; } } }

    internal void MarkRunning()
    {
        lock (_gate) { State = TurnState.Running; }
    }

    /// <summary>
    /// Stop this turn. A running one has its generation cancelled; a queued one is marked so it is skipped
    /// when its turn comes. Idempotent — two surfaces pressing the same button is the ordinary case.
    /// </summary>
    internal void Stop()
    {
        lock (_gate)
        {
            if (Stopping || State == TurnState.Done)
                return;
            Stopping = true;
        }
        _cts.Cancel();
    }

    internal void Finish()
    {
        lock (_gate)
        {
            State = TurnState.Done;
            foreach (var consumer in _consumers)
                consumer.Complete();
        }
        _finished.TrySetResult();
        _cts.Dispose();
    }

    /// <summary>
    /// Record a frame into the session's own state and hand it to every consumer. Both halves happen under
    /// one lock, so a consumer attaching concurrently either sees the frame in its snapshot or receives it
    /// after — never neither.
    /// </summary>
    internal void Broadcast(TurnFrame frame, Action<TurnFrame> alsoPublish)
    {
        lock (_gate)
        {
            Accumulate(frame);
            foreach (var consumer in _consumers)
                consumer.Offer(frame);
        }
        alsoPublish(frame);
    }

    private void Accumulate(TurnFrame frame)
    {
        switch (frame.Name)
        {
            case TurnStream.TextDelta when frame.Payload is TokenEvent token:
                _text.Append(token.Text);
                break;
            case TurnStream.ThinkingDelta when frame.Payload is ThinkingEvent thinking:
                _thinking.Append(thinking.Text);
                break;
            case TurnStream.ToolStart when frame.Payload is ToolStartEvent start:
                _tools.Add(new TurnToolState(start.Id, start.Tool, start.Arguments, "running", null, null));
                break;
            case TurnStream.ToolResult when frame.Payload is ToolResultEvent result:
            {
                var at = _tools.FindLastIndex(t => t.Id == result.Id);
                var done = new TurnToolState(
                    result.Id, result.Tool,
                    at >= 0 ? _tools[at].Arguments : ToolArguments.Empty,
                    "done", result.Summary, result.Result);
                if (at >= 0) _tools[at] = done; else _tools.Add(done);
                break;
            }
            case TurnStream.CommandProposed:
                _proposals.Add(frame.Payload);
                break;
            case TurnStream.Done when frame.Payload is DoneEvent done:
                _done = done;
                break;
            case TurnStream.Error when frame.Payload is StreamErrorEvent error:
                _error = error;
                break;
        }
    }

    /// <summary>
    /// Attach a consumer and hand back the state it must render before the frames start arriving. Taken
    /// under the lock so nothing can slip between the snapshot and the subscription.
    /// </summary>
    internal (TurnConsumer Consumer, TurnAttachEvent Attach) Attach(IReadOnlyList<QueuedTurn> queued)
    {
        lock (_gate)
        {
            var consumer = new TurnConsumer();
            _consumers.Add(consumer);
            if (State == TurnState.Done)
                consumer.Complete();
            return (consumer, SnapshotLocked(queued));
        }
    }

    internal void Detach(TurnConsumer consumer)
    {
        lock (_gate) { _consumers.Remove(consumer); }
    }

    /// <summary>The redraw a consumer that fell behind is given: drop its backlog and restate everything.</summary>
    internal TurnAttachEvent Redraw(TurnConsumer consumer, IReadOnlyList<QueuedTurn> queued)
    {
        lock (_gate)
        {
            consumer.Redrawn();
            return SnapshotLocked(queued);
        }
    }

    public TurnAttachEvent Snapshot(IReadOnlyList<QueuedTurn> queued)
    {
        lock (_gate) { return SnapshotLocked(queued); }
    }

    private TurnAttachEvent SnapshotLocked(IReadOnlyList<QueuedTurn> queued) => new(
        TurnId,
        ChatId,
        Run.Prompt,
        State switch
        {
            TurnState.Queued => "queued",
            TurnState.Running => Stopping ? "stopping" : "running",
            _ => "done",
        },
        _text.ToString(),
        _thinking.Length == 0 ? null : _thinking.ToString(),
        [.. _tools],
        [.. _proposals],
        queued,
        _done,
        _error);
}
