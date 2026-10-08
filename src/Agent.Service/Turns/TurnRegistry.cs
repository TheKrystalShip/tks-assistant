using System.Collections.Concurrent;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Conversation;
using TheKrystalShip.Agent.Service.Speech;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>What asking for a turn produced.</summary>
public enum TurnAdmission
{
    /// <summary>Nothing was running, so it started.</summary>
    Running,

    /// <summary>Something was running, so it waits its turn.</summary>
    Queued,

    /// <summary>Too many are already waiting; nothing was accepted.</summary>
    QueueFull,
}

public sealed record TurnAdmissionResult(TurnAdmission Outcome, TurnSession? Session);

/// <summary>
/// The first watcher of a turn, attached before the turn began running, so it misses nothing — not even
/// a frame the snapshot does not restate.
/// </summary>
public sealed class TurnWatch
{
    internal TurnWatch(TurnConsumer consumer, TurnAttachEvent attach)
    {
        Consumer = consumer;
        Attach = attach;
    }

    internal TurnConsumer Consumer { get; }

    /// <summary>The turn as it stood when the watcher attached.</summary>
    public TurnAttachEvent Attach { get; }
}

/// <summary>
/// The running turns, one per conversation, and what is waiting behind each.
/// </summary>
/// <remarks>
/// A conversation runs <b>one turn at a time</b>: the model is answering into a single history, and two
/// turns against it would each read a context the other has not written yet. A second prompt therefore
/// waits rather than racing — up to <see cref="TurnRegistry.QueueDepth"/> of them, after which the answer
/// is that there are too many, not a longer queue nobody remembers asking for.
/// </remarks>
public interface ITurnRegistry
{
    /// <summary>Start the turn, or queue it behind what is running, or refuse it.</summary>
    TurnAdmissionResult Admit(AssistantCaller caller, AssistantConversation conversation, TurnRun run);

    /// <summary>
    /// <see cref="Admit"/>, with the caller attached as the turn's first watcher before it begins running.
    /// The watch is null when the turn was refused.
    /// </summary>
    (TurnAdmissionResult Admission, TurnWatch? Watch) AdmitWatched(
        AssistantCaller caller, AssistantConversation conversation, TurnRun run);

    /// <summary>The turn running on a conversation, by its stored key, if any.</summary>
    TurnSession? Running(string conversationId);

    /// <summary>What is waiting on a conversation, in the order it will run.</summary>
    IReadOnlyList<QueuedTurn> Queued(string conversationId);

    /// <summary>
    /// Stop a running turn or cancel a queued one. Scoped to <paramref name="ownerKey"/>, so a turn id is no
    /// handle on somebody else's conversation. Idempotent: <c>true</c> means it was found and is ending.
    /// </summary>
    bool Cancel(string turnId, string ownerKey);

    /// <summary>
    /// Stop any running turn whose person is no longer around. A turn survives the surface that started
    /// it, but not its person leaving: a reply nobody will read must not go on being generated.
    /// </summary>
    void SweepAbandoned(TimeSpan grace);
}

/// <inheritdoc/>
internal sealed class TurnRegistry : ITurnRegistry
{
    /// <summary>How many turns may wait behind the running one. Enough to type a couple of follow-ups
    /// ahead; short enough that a queue never becomes a backlog with the model committed to it.</summary>
    public const int QueueDepth = 3;

    private readonly ConcurrentDictionary<string, ConversationTurns> _byConversation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TurnSession> _byTurnId = new(StringComparer.Ordinal);

    private readonly IServiceScopeFactory _scopes;
    private readonly IAssistantTurnRunner _runner;
    private readonly IConversationEventBus _bus;
    private readonly ISpokenReplies _voice;
    private readonly IOptions<ConversationOptions> _conversationOptions;
    private readonly ILogger<TurnRegistry> _log;

    public TurnRegistry(
        IServiceScopeFactory scopes,
        IAssistantTurnRunner runner,
        IConversationEventBus bus,
        ISpokenReplies voice,
        IOptions<ConversationOptions> conversationOptions,
        ILogger<TurnRegistry> log)
    {
        _scopes = scopes;
        _runner = runner;
        _bus = bus;
        _voice = voice;
        _conversationOptions = conversationOptions;
        _log = log;
    }

    /// <summary>One conversation's running turn and the turns waiting behind it.</summary>
    private sealed class ConversationTurns
    {
        public readonly Lock Gate = new();
        public TurnSession? Running;
        public readonly List<TurnSession> Queue = [];
    }

    public TurnAdmissionResult Admit(AssistantCaller caller, AssistantConversation conversation, TurnRun run) =>
        AdmitCore(caller, conversation, run, watched: false).Admission;

    public (TurnAdmissionResult Admission, TurnWatch? Watch) AdmitWatched(
        AssistantCaller caller, AssistantConversation conversation, TurnRun run) =>
        AdmitCore(caller, conversation, run, watched: true);

    private (TurnAdmissionResult Admission, TurnWatch? Watch) AdmitCore(
        AssistantCaller caller, AssistantConversation conversation, TurnRun run, bool watched)
    {
        var turns = _byConversation.GetOrAdd(conversation.Key, _ => new ConversationTurns());
        TurnSession session;
        bool startNow;

        lock (turns.Gate)
        {
            if (turns.Running is not null && turns.Queue.Count >= QueueDepth)
                return (new TurnAdmissionResult(TurnAdmission.QueueFull, null), null);

            session = new TurnSession("t_" + Guid.NewGuid().ToString("N"), caller, conversation, run);
            _byTurnId[session.TurnId] = session;

            startNow = turns.Running is null;
            if (startNow) turns.Running = session;
            else turns.Queue.Add(session);
        }

        if (startNow)
        {
            var started = Launch(turns, session, watched);
            return (new TurnAdmissionResult(TurnAdmission.Running, session), started);
        }

        // A watcher of a queued turn is attached before anything else can happen to it, and is told when
        // it starts running by the attach frame its launch publishes.
        var waiting = watched ? Watch(session) : null;

        // The queue is part of what every attached surface can see, so a prompt never waits invisibly.
        PublishQueue(session);
        return (new TurnAdmissionResult(TurnAdmission.Queued, session), waiting);
    }

    private TurnWatch Watch(TurnSession session)
    {
        var (consumer, attach) = session.Attach(Queued(session.ConversationId));
        return new TurnWatch(consumer, attach);
    }

    public TurnSession? Running(string conversationId) =>
        _byConversation.TryGetValue(conversationId, out var turns) ? turns.Running : null;

    public IReadOnlyList<QueuedTurn> Queued(string conversationId)
    {
        if (!_byConversation.TryGetValue(conversationId, out var turns))
            return [];
        lock (turns.Gate)
            return [.. turns.Queue.Select(s => new QueuedTurn(s.TurnId, s.Run.Prompt))];
    }

    public bool Cancel(string turnId, string ownerKey)
    {
        if (!_byTurnId.TryGetValue(turnId, out var session))
            return false;
        // A turn id names one person's turn. Anyone else asking is told there is no such turn rather than
        // that there is one they may not touch.
        if (!string.Equals(session.Caller.OwnerKey, ownerKey, StringComparison.Ordinal))
            return false;

        // Stopping a running turn cancels its generation; a queued one is marked and skipped when its place
        // comes up. Either way what is behind it is untouched — a stop means "this one", never "everything
        // I asked for".
        session.Stop();
        if (session.State == TurnState.Queued)
            Retire(session);
        return true;
    }

    public void SweepAbandoned(TimeSpan grace)
    {
        foreach (var (_, session) in _byTurnId)
        {
            if (session.State != TurnState.Running || session.Stopping)
                continue;
            // Attached right now counts, and so does a person whose surfaces have only just gone — a screen
            // locking or a network changing hands is not somebody leaving.
            if (session.ConsumerCount > 0 || _bus.PresentWithin(session.Caller.OwnerKey, grace))
                continue;

            _log.LogInformation(
                "Turn {TurnId} has nobody watching and nobody present — stopping it", session.TurnId);
            session.Stop();
        }
    }

    /// <summary>Take a turn off the queue (it was cancelled before it ever ran) and say so.</summary>
    private void Retire(TurnSession session)
    {
        if (_byConversation.TryGetValue(session.ConversationId, out var turns))
        {
            lock (turns.Gate) { turns.Queue.Remove(session); }
        }
        _byTurnId.TryRemove(session.TurnId, out _);
        session.Finish();
        PublishQueue(session);
    }

    /// <summary>
    /// Start the turn running. A watcher asked for is attached after the turn has announced itself and
    /// before its runner produces anything, so its snapshot says running and it misses no frame.
    /// </summary>
    private TurnWatch? Launch(ConversationTurns turns, TurnSession session, bool watched = false)
    {
        session.MarkRunning();

        // A turn announces itself to everything watching, so they learn the prompt and start a bubble to
        // render into. Its own consumers get it too: a caller that posted while something else was
        // answering has been holding a queued session, and this is what tells it its turn is now running.
        Publish(session, new TurnFrame(
            ConversationStream.TurnAttach, session.Snapshot(Queued(session.ConversationId))));

        var watch = watched ? Watch(session) : null;

        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(session);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Turn {TurnId} failed outside its own error handling", session.TurnId);
            }
            finally
            {
                session.Finish();
                _byTurnId.TryRemove(session.TurnId, out _);

                // Before the next turn rather than after this one's reply, which are the same moment from
                // here: the answer has been delivered, so nothing a person waits on is delayed — and a turn
                // queued behind this one inherits the smaller context instead of racing the checkpoint
                // being written under it.
                await CompactIfFullAsync(session);

                StartNext(turns, session);
            }
        });

        return watch;
    }

    /// <summary>
    /// Folds the conversation into a checkpoint when the turn that just ran left the context window close
    /// to full, by what the backend measured; <see cref="ContextCompaction"/> holds the rule.
    /// </summary>
    private async Task CompactIfFullAsync(TurnSession session)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var usage = session.Done?.Usage;
            var host = scope.ServiceProvider.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
            await ContextCompaction.CompactIfFullAsync(
                scope.ServiceProvider.GetRequiredService<IConversationCompactor>(),
                host.Plugin,
                session.ConversationId,
                host.Family,
                usage is null ? null : new LlmUsage(usage.PromptTokens, usage.ResponseTokens, usage.ContextWindow),
                _conversationOptions.Value.CompactAtPercent,
                _log);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not compact {Conversation}", session.ConversationId);
        }
    }

    /// <summary>Hand the conversation to whatever was waiting, skipping anything cancelled meanwhile.</summary>
    private void StartNext(ConversationTurns turns, TurnSession finished)
    {
        TurnSession? next = null;
        lock (turns.Gate)
        {
            if (ReferenceEquals(turns.Running, finished))
                turns.Running = null;

            while (turns.Queue.Count > 0)
            {
                var candidate = turns.Queue[0];
                turns.Queue.RemoveAt(0);
                if (candidate.Stopping)
                {
                    _byTurnId.TryRemove(candidate.TurnId, out _);
                    candidate.Finish();
                    continue;
                }
                next = candidate;
                turns.Running = candidate;
                break;
            }
        }

        PublishQueue(finished);
        if (next is not null)
            Launch(turns, next);
    }

    /// <summary>
    /// Run one turn through the host's runner and broadcast what it produces. Producing the frames once,
    /// here, rather than per consumer is what makes two surfaces watching one turn see the same thing.
    /// </summary>
    private async Task RunAsync(TurnSession session)
    {
        // The turn's last frame, held back while a spoken turn finishes saying itself.
        TurnFrame? ending = null;

        // Read aloud while it is written, when the surface that asked wants that and this assistant has a
        // voice. It is fed the same text deltas the reader is receiving and emits its own frames beside
        // them; nothing about the turn waits for it.
        await using ISpokenReply? spoken = session.Run.Speak && _voice.Available
            ? _voice.Begin(
                (seq, mime, audio) => Publish(session, new TurnFrame(
                    TurnStream.AudioDelta, new AudioEvent(seq, mime, Convert.ToBase64String(audio)))),
                session.Token)
            : null;

        var context = new AssistantTurnContext(
            session.TurnId, session.Caller, session.Conversation, session.Run, session);

        try
        {
            await foreach (var frame in _runner.RunAsync(context, session.Token))
            {
                // Before the frame is published, so the sentence is on its way to the engine while the
                // words are on their way to the reader.
                if (spoken is not null && frame is { Name: TurnStream.TextDelta, Payload: TokenEvent token })
                    spoken.Take(token.Text);

                // A spoken turn is not over when its last word is written — the last sentence is still being
                // synthesised. The terminal frame is held until the audio has caught up, because `done` is
                // what a client tears its turn down on.
                if (spoken is not null && frame.Name == TurnStream.Done)
                {
                    ending = frame;
                    continue;
                }

                Publish(session, frame);
            }

            if (spoken is not null) await spoken.FinishAsync();
            if (ending is not null) Publish(session, ending);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            // A stop, or nobody left to watch. The host has recorded the turn with whatever it had; the
            // terminal frame below is what tells the surfaces it is over.
            Publish(session, new TurnFrame(
                TurnStream.Done, new DoneEvent(session.TextSoFar, DateTimeOffset.UtcNow, null, 0)));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Turn {TurnId} in {Conversation} failed", session.TurnId, session.ConversationId);
            Publish(session, new TurnFrame(
                TurnStream.Error, new StreamErrorEvent("assistant_failed", "The assistant failed.")));
        }
    }

    /// <summary>Record the frame on the session, hand it to its direct consumers, and put it on the event
    /// stream of every surface attached to this conversation.</summary>
    private void Publish(TurnSession session, TurnFrame frame) =>
        session.Broadcast(frame, f => _bus.PublishToAttached(
            session.Caller.OwnerKey, session.ChatId, new ConversationEvent(f.Name, f.Payload)));

    /// <summary>
    /// Restate what is waiting on a conversation. The queue is state rather than an event — a surface that
    /// just attached must see it too — so it is re-sent whole whenever it changes.
    /// </summary>
    private void PublishQueue(TurnSession session)
    {
        var queued = Queued(session.ConversationId);
        var running = Running(session.ConversationId);
        _bus.PublishToAttached(
            session.Caller.OwnerKey, session.ChatId,
            new ConversationEvent(
                ConversationStream.TurnQueue,
                new TurnQueueEvent(session.ChatId, running?.TurnId, queued)));
    }
}

/// <summary>
/// Ends turns nobody is around for. A turn deliberately outlives the surface that asked for it — that is
/// what lets a phone lock its screen while a desktop watches the reply — but it does not outlive its
/// person. The grace window separates leaving from a screen locking or a network changing hands, which is
/// why this checks periodically rather than reacting to a disconnect.
/// </summary>
internal sealed class TurnPresenceWorker(ITurnRegistry turns, ILogger<TurnPresenceWorker> log) : BackgroundService
{
    /// <summary>How long a person may be entirely absent before their running turn is stopped.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation(
            "Turn presence: a running turn is stopped once its person has been away for {Grace}s",
            Grace.TotalSeconds);

        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                turns.SweepAbandoned(Grace);
            }
            catch (Exception ex)
            {
                // A sweep that throws must not take the worker with it — the next tick tries again.
                log.LogError(ex, "Turn presence sweep failed");
            }
        }
    }
}
