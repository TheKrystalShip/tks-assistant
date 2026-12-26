using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>
/// One conversation of the person, open on the connection. It shows every turn of the conversation, whoever began it, one
/// after another in the order they were begun: a turn is followed at the harness, and none is shown from the answer to the
/// message that opened it.
/// </summary>
internal sealed class Session(PersonHarness harness, Connection client, string id, CancellationToken stopping)
{
    // How long a closing session waits for its work to say that it stopped.
    private static readonly TimeSpan StopsWithin = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();

    // The messages that no turn has taken yet, by their id.
    private readonly Dictionary<string, Prompt> _prompts = [];

    // The ids of the messages the conversation holds, so a message sent again is answered and not told twice.
    private readonly HashSet<string> _inserted = [];

    // The message each turn answers, once it is known.
    private readonly Dictionary<string, string> _messageOf = [];
    // The files of each message that no turn has shown yet.
    private readonly Dictionary<string, IReadOnlyList<ContentBlock>> _filesOf = [];
    private readonly HashSet<string> _seen = [];
    private readonly List<string> _open = [];
    private IReadOnlyList<PendingInput> _inbox = [];

    private Channel<TurnStartedEvent> _turns = Channel.CreateUnbounded<TurnStartedEvent>();
    private CancellationTokenSource _following = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private Task _shown = Task.CompletedTask;
    private Task _sent = Task.CompletedTask;
    private DateTimeOffset _openedAt = DateTimeOffset.UtcNow;
    private AskedQuestion? _asked;
    private string? _title;
    private bool _thinks;
    private IReadOnlyList<ConversationRule> _rules = [];
    private bool _closing;

    /// <summary>A message the client sent, from its request until a turn takes it.</summary>
    private sealed class Prompt(string messageId, string text, IReadOnlyList<PromptFile> files)
    {
        public string MessageId { get; } = messageId;
        public string Text { get; } = text;
        public IReadOnlyList<PromptFile> Files { get; } = files;

        /// <summary>The requests that sent it: more than one when the client sent it again.</summary>
        public List<RequestId> Requests { get; } = [];

        /// <summary>Set once the harness holds the message for later.</summary>
        public bool Held { get; set; }
        public bool Cancelled { get; set; }

        /// <summary>Set once the harness holds it no longer, and no turn began on it.</summary>
        public bool Gone { get; set; }
    }

    // ---- opening ------------------------------------------------------------------------------

    /// <summary>
    /// Reads the conversation as it stands and tells the client: its history when it asked for it, then what runs now.
    /// <see cref="Start"/> shows what runs, and all that comes after.
    /// </summary>
    /// <returns>False when the person has no such conversation.</returns>
    public async Task<bool> OpenAsync(bool replay, CancellationToken cancellationToken)
    {
        await _following.CancelAsync();
        await _shown;

        ConversationInfo? info;
        IReadOnlyList<HistoryTurn> history;
        IReadOnlyList<TurnStartedEvent> running;
        while (true)
        {
            lock (_gate)
            {
                _following = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                _turns = Channel.CreateUnbounded<TurnStartedEvent>();
                _openedAt = DateTimeOffset.UtcNow;
                _seen.Clear();
                _open.Clear();
            }

            info = (await harness.ConversationsAsync(cancellationToken)).FirstOrDefault(c => c.Id == id);
            if (info is null)
                return false;
            var before = await harness.HistoryAsync(id, cancellationToken);
            running = [.. (await harness.RunningAsync(cancellationToken)).Where(t => t.ConversationId == id)];
            history = await harness.HistoryAsync(id, cancellationToken);
            // A turn that ended while this was read would be in one of the answers and not in the other: read again.
            if (before.Count(Ended) == history.Count(Ended))
                break;
        }

        lock (_gate)
        {
            // The turn that runs stands in the history as far as it has come. It is shown by being followed.
            if (running.Count > 0 && history is [.., { } last] && !Ended(last))
            {
                history = [.. history.SkipLast(1)];
                if (last.MessageId is { } message)
                    _messageOf[running[0].TurnId] = message;
            }

            foreach (var turn in history)
                _inserted.UnionWith(turn.Steers.Select(s => s.MessageId).Prepend(turn.MessageId).OfType<string>());
            foreach (var turn in running)
                Enqueue(turn);
        }

        _asked = history is [.., { Tools: [.., { Questions: [var only] }] }] ? only : null;
        if (replay)
        {
            for (var i = 0; i < history.Count; i++)
                new ShownTurn(client, id, history[i].MessageId ?? $"{id}/{i}").Replay(history[i], await FilesAsync(history[i], cancellationToken));
            Tell(new ReplayComplete());
        }

        _title = info.Title;
        Tell(new SessionInfoUpdate(info.Title, info.LastActivityAt));
        Tell(new StateUpdate(running.Count > 0 ? StateUpdate.Running : StateUpdate.Idle));
        return true;
    }

    /// <summary>Begins to show the turns of the conversation.</summary>
    public void Start() => _shown = Task.Run(ShowAsync, CancellationToken.None);

    private static bool Ended(HistoryTurn turn) => turn.Outcome != "unfinished";

    // ---- messages -----------------------------------------------------------------------------

    /// <summary>Takes a message. Its request is answered once a turn takes it, which may be when the turns before it have ended.</summary>
    /// <returns>False when the session is closing.</returns>
    public bool Send(RequestId request, string text, IReadOnlyList<PromptFile> files, string? key)
    {
        var messageId = "acp_" + (key is null
            ? Guid.NewGuid().ToString("N")
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}\n{key}")))[..32]);
        lock (_gate)
        {
            if (_closing)
                return false;
            if (_inserted.Contains(messageId))
            {
                Answer(request, messageId);
                return true;
            }

            if (!_prompts.TryGetValue(messageId, out var prompt))
            {
                _prompts[messageId] = prompt = new Prompt(messageId, text, files);
                if (files.Count > 0)
                    _filesOf[messageId] = [.. files.Select(f => f.Shown)];
                _sent = SendAfterAsync(_sent, prompt);
            }

            prompt.Requests.Add(request);
            return true;
        }
    }

    // One at a time, so the harness holds them in the order they were sent.
    private async Task SendAfterAsync(Task before, Prompt prompt)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (prompt.Cancelled)
            {
                Drop(prompt, RpcException.Cancelled().Error);
                return;
            }

            // A question is answered by the message after it, and by no later one.
            var asked = prompt.Text.Length <= 2000 ? Interlocked.Exchange(ref _asked, null) : null;
            var uploads = new List<string>();
            foreach (var file in prompt.Files)
                uploads.Add(await harness.UploadAsync(file.Name, file.Bytes, stopping));
            var turnId = await harness.SendAsync(id, prompt.MessageId, prompt.Text, uploads, asked, stopping);
            if (turnId is not null)
                lock (_gate)
                    Begin(turnId, prompt.MessageId);
            else
            {
                lock (_gate)
                    prompt.Held = true;
                if (prompt.Cancelled)
                    await harness.WithdrawAsync(id, prompt.MessageId, stopping);
            }
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            Drop(prompt, ex is HarnessException refused ? AcpAgent.ErrorOf(refused) : RpcException.Cancelled().Error);
        }
    }

    // A turn begins on a message. It is known here when the harness answers the message and when it tells of the turn,
    // whichever comes first.
    private void Begin(string turnId, string? messageId)
    {
        if (messageId is not null)
        {
            _messageOf[turnId] = messageId;
            Insert(messageId, turnId);
        }

        if (!_seen.Contains(turnId) && !_open.Contains(turnId))
            _open.Add(turnId);
    }

    // A turn took the message: its requests are answered, and a cancel that came before stops the turn.
    private void Insert(string messageId, string turnId)
    {
        _inserted.Add(messageId);
        if (!_prompts.Remove(messageId, out var prompt))
            return;
        foreach (var request in prompt.Requests)
            Answer(request, messageId);
        if (prompt.Cancelled)
            _ = Try(harness.CancelTurnAsync(turnId, stopping));
    }

    private void Drop(Prompt prompt, RpcError error)
    {
        lock (_gate)
        {
            _filesOf.Remove(prompt.MessageId);
            if (_prompts.Remove(prompt.MessageId))
                foreach (var request in prompt.Requests)
                    client.Fail(request, error);
            EndIfDone();
        }
    }

    private void Answer(RequestId request, string messageId) =>
        client.Answer(request, new PromptResult(messageId), AcpJsonContext.Default.AnswerPromptResult);

    // ---- settings and commands ----------------------------------------------------------------

    private const string Think = "think";
    private const string Allow = "allow:";

    /// <summary>Reads the session's settings as they stand.</summary>
    public async Task<IReadOnlyList<ConfigOption>> SettingsAsync(CancellationToken cancellationToken)
    {
        var (thinks, rules) = (await harness.ThinksAsync(id, cancellationToken), await harness.RulesAsync(id, cancellationToken));
        lock (_gate)
        {
            (_thinks, _rules) = (thinks, rules);
            return Options();
        }
    }

    /// <summary>Changes one of them.</summary>
    /// <returns>All of them as they stand after, or null when the session has no such setting.</returns>
    public async Task<IReadOnlyList<ConfigOption>?> SetAsync(string configId, bool value, CancellationToken cancellationToken)
    {
        if (configId == Think)
        {
            var thinks = await harness.ThinkAsync(id, value, cancellationToken);
            lock (_gate)
                _thinks = thinks;
        }
        else if (configId.StartsWith(Allow, StringComparison.Ordinal) && _rules.Any(r => Allow + r.Permission == configId))
        {
            var rules = await harness.AllowAsync(id, configId[Allow.Length..], value, cancellationToken);
            lock (_gate)
                _rules = rules;
        }
        else
            return null;

        lock (_gate)
            return Options();
    }

    /// <summary>Changes one of them while the session is open, and tells of it as of a change made anywhere else.</summary>
    /// <returns>All of them as they stand after, or null when the session has no such setting.</returns>
    public async Task<IReadOnlyList<ConfigOption>?> ChangeAsync(string configId, bool value, CancellationToken cancellationToken)
    {
        IReadOnlyList<ConfigOption> before;
        lock (_gate)
            before = Options();
        var after = await SetAsync(configId, value, cancellationToken);
        if (after is not null && !after.SequenceEqual(before))
            Tell(new ConfigUpdate(after));
        return after;
    }

    private List<ConfigOption> Options() =>
    [
        new(Think, "Think before answering", _thinks, "thought_level"),
        .. _rules.Select(r => new ConfigOption(
            Allow + r.Permission, r.Permission == ConversationRules.EveryAsk ? "Allow everything here" : $"Allow here: {r.Title}", r.Allowed, "_allow", r.Title)),
    ];

    public void Offer(IReadOnlyList<AvailableCommand> commands)
    {
        // Nothing is said of a session once its close is answered.
        lock (_gate)
        {
            if (!_closing)
                Tell(new CommandsUpdate(commands));
        }
    }

    /// <summary>Runs a command of the harness's in the conversation, shown as a message and its answer.</summary>
    /// <returns>False when the session is closing.</returns>
    /// <exception cref="RpcException">The assistant is at work in it.</exception>
    public bool Run(RequestId request, string command)
    {
        lock (_gate)
        {
            if (_closing)
                return false;
            if (_open.Count > 0 || _prompts.Count > 0)
                throw RpcException.InvalidParams($"The assistant is at work. Send /{command} when it has ended.");
        }

        _ = RunAsync(request, command);
        return true;
    }

    private async Task RunAsync(RequestId request, string command)
    {
        var message = "acp_" + Guid.NewGuid().ToString("N");
        var compaction = command == "compact" ? $"{message}/compaction" : null;
        Answer(request, message);
        Tell(new UserMessage(message, [new TextBlock($"/{command}")]));
        Tell(new StateUpdate(StateUpdate.Running));
        if (compaction is not null)
            Tell(new CompactionUpdate(compaction, CompactionStatus.InProgress));

        StateUpdate end;
        try
        {
            var result = await harness.CommandAsync(command, id, null, stopping);
            if (compaction is not null)
                Tell(new CompactionUpdate(
                    compaction, CompactionStatus.Completed, result.Compaction is { Compacted: true, Summary: { Length: > 0 } summary } ? [new TextBlock(summary)] : null));
            Tell(new AgentMessage($"{message}/1", [new TextBlock(result.Message)]));
            end = new StateUpdate(StateUpdate.Idle, StopReasons.EndTurn);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            var why = ex is HarnessException refused ? AcpAgent.ErrorOf(refused).Message : "Stopped.";
            if (compaction is not null)
                Tell(new CompactionUpdate(compaction, CompactionStatus.Failed, Error: why));
            end = Failed(why);
        }

        // A turn that another surface began meanwhile says itself how it stands.
        lock (_gate)
            if (_open.Count == 0)
                Tell(end);
    }

    // What the person attached to a turn of the history: a picture as it is, any other file by its name.
    private async Task<IReadOnlyList<ContentBlock>> FilesAsync(HistoryTurn turn, CancellationToken cancellationToken)
    {
        var files = new List<ContentBlock>();
        foreach (var file in turn.Attachments)
            files.Add(file.MimeType.StartsWith("image/", StringComparison.Ordinal)
                && await harness.AttachmentAsync(id, file.Id, cancellationToken) is { } bytes
                    ? new ImageBlock(Convert.ToBase64String(bytes), file.MimeType, PromptFile.UriOf(file.Name))
                    : new LinkBlock(file.Name, PromptFile.UriOf(file.Name), file.MimeType));
        return files;
    }

    // ---- stopping -----------------------------------------------------------------------------

    /// <summary>Stops the turns the session shows or is about to, and takes back the messages no turn has taken.</summary>
    public async Task CancelAsync()
    {
        List<Prompt> held;
        List<string> turns;
        lock (_gate)
        {
            foreach (var prompt in _prompts.Values)
                prompt.Cancelled = true;
            held = [.. _prompts.Values.Where(p => p.Held)];
            turns = [.. _open];
        }

        // The messages first: a turn that ends is followed by the one that waits.
        foreach (var prompt in held)
            await Try(harness.WithdrawAsync(id, prompt.MessageId, stopping));
        foreach (var turn in turns)
            await Try(harness.CancelTurnAsync(turn, stopping));
    }

    /// <summary>Takes back the message of one request, unless a turn has taken it.</summary>
    /// <returns>Whether the request is one of the session's.</returns>
    public bool CancelRequest(RequestId request)
    {
        lock (_gate)
        {
            if (_prompts.Values.FirstOrDefault(p => p.Requests.Contains(request)) is not { } prompt)
                return false;
            // One that is on its way is left: whether a turn takes it at once is not known.
            if (prompt.Held)
            {
                prompt.Cancelled = true;
                _ = Try(harness.WithdrawAsync(id, prompt.MessageId, stopping));
            }

            return true;
        }
    }

    /// <summary>Stops the session's work, tells its end, and shows nothing after.</summary>
    public async Task CloseAsync()
    {
        lock (_gate)
            _closing = true;
        await CancelAsync();
        lock (_gate)
            EndIfDone();
        try
        {
            await _shown.WaitAsync(StopsWithin, stopping);
        }
        catch (TimeoutException)
        {
            Log.Write("A session was closed before its work said that it stopped.");
            await _following.CancelAsync();
            await _shown;
            Tell(new StateUpdate(StateUpdate.Idle, StopReasons.Cancelled));
            foreach (var prompt in _prompts.Values.ToList())
                Drop(prompt, RpcException.Cancelled().Error);
        }
    }

    // A closing session has shown all once no turn is open and no message waits for one.
    private void EndIfDone()
    {
        if (_closing && _open.Count == 0 && _prompts.Count == 0)
            _turns.Writer.TryComplete();
    }

    // ---- the person's events ------------------------------------------------------------------

    /// <summary>Takes an event of the conversation. Events come one at a time, in the harness's order.</summary>
    public void Take(HarnessFrame frame)
    {
        lock (_gate)
            switch (frame)
            {
                // The events begin with those of the past. A turn begun before the session was opened is in its history,
                // or was found running.
                case TurnStartedEvent started when started.StartedAt >= _openedAt:
                    Enqueue(started);
                    break;

                case ConversationSwitchesEvent switched when switched.Think != _thinks:
                    _thinks = switched.Think;
                    Tell(new ConfigUpdate(Options()));
                    break;

                case ConversationRulesEvent ruled when !ruled.Rules.Select(r => r.Allowed).SequenceEqual(_rules.Select(r => r.Allowed)):
                    _rules = ruled.Rules;
                    Tell(new ConfigUpdate(Options()));
                    break;

                case InboxUpdatedEvent updated:
                    foreach (var gone in _inbox.Where(was => updated.Inputs.All(i => i.MessageId != was.MessageId)))
                        if (_prompts.TryGetValue(gone.MessageId, out var prompt))
                            prompt.Gone = true;
                    _inbox = updated.Inputs;
                    DropGone();
                    break;
            }
    }

    /// <summary>Takes a turn that is found running, unless it is known.</summary>
    public void Found(TurnStartedEvent turn)
    {
        lock (_gate)
            Enqueue(turn);
    }

    private void Enqueue(TurnStartedEvent turn)
    {
        if (_seen.Contains(turn.TurnId))
            return;

        // The oldest message that waited with these words is the one the turn was begun on.
        if (turn.Source is null && _inbox.FirstOrDefault(i => i.Source is null && i.Text == turn.Prompt) is { } taken)
        {
            _inbox = [.. _inbox.Where(i => i != taken)];
            Begin(turn.TurnId, taken.MessageId);
        }

        Begin(turn.TurnId, null);
        _seen.Add(turn.TurnId);
        _turns.Writer.TryWrite(turn);
    }

    // A message that left the inbox with no turn begun on it was taken back, unless the turn that runs took it, which that
    // turn tells before it ends.
    private void DropGone()
    {
        foreach (var prompt in _prompts.Values.Where(p => p.Gone && (p.Cancelled || _open.Count == 0)).ToList())
            Drop(prompt, RpcException.Cancelled().Error);
    }

    // ---- showing ------------------------------------------------------------------------------

    private async Task ShowAsync()
    {
        var ct = _following.Token;
        try
        {
            await foreach (var turn in _turns.Reader.ReadAllAsync(ct))
            {
                // The answer to a message on its way says which turn is its own.
                await _sent.WaitAsync(ct);
                await ShowTurnAsync(turn, ct);
                await Try(TellTitleAsync(ct));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ShowTurnAsync(TurnStartedEvent turn, CancellationToken ct)
    {
        string message;
        IReadOnlyList<ContentBlock>? files;
        lock (_gate)
        {
            if (!_messageOf.TryGetValue(turn.TurnId, out message!))
                _messageOf[turn.TurnId] = message = turn.TurnId;
            _inserted.Add(message);
            _filesOf.Remove(message, out files);
        }

        var shown = new ShownTurn(client, id, message);
        if (turn.Source is null)
            shown.User(turn.Prompt, files: files);
        Tell(new StateUpdate(StateUpdate.Running));

        var end = Failed("The assistant was restarted and the turn was cut off.");
        var asks = new Dictionary<string, long>();
        try
        {
            await foreach (var frame in harness.FollowTurnAsync(turn.TurnId, ct))
                switch (frame)
                {
                    case PermissionAskedFrame asked:
                        Tell(new StateUpdate(StateUpdate.RequiresAction));
                        asks[asked.Request.RequestId] = Ask(turn.TurnId, asked.Request, shown);
                        break;

                    case PermissionRepliedFrame replied when asks.Remove(replied.RequestId, out var ask):
                        client.Withdraw(ask);
                        if (asks.Count == 0)
                            Tell(new StateUpdate(StateUpdate.Running));
                        break;

                    case TurnFinalFrame final:
                        shown.Final(final.Text);
                        end = new StateUpdate(StateUpdate.Idle, final.Outcome == "capHit" ? StopReasons.MaxTurnRequests : StopReasons.EndTurn);
                        break;

                    case TurnErrorFrame error:
                        end = error.Code == TurnEndOutcomes.Cancelled
                            ? new StateUpdate(StateUpdate.Idle, StopReasons.Cancelled)
                            : Failed(error.Message);
                        break;

                    default:
                        if (frame is InputDeliveredFrame { MessageId: { } steered })
                            lock (_gate)
                                Insert(steered, turn.TurnId);
                        shown.Show(frame);
                        break;
                }
        }
        finally
        {
            foreach (var ask in asks.Values)
                client.Withdraw(ask);
        }

        shown.EndCalls(end.StopReason == StopReasons.Cancelled ? ToolStatus.Cancelled : ToolStatus.Failed);
        Volatile.Write(ref _asked, shown.Asked);
        Tell(end);
        lock (_gate)
        {
            _open.Remove(turn.TurnId);
            DropGone();
            EndIfDone();
        }
    }

    private static StateUpdate Failed(string message) =>
        new(StateUpdate.Idle, StopReasons.Error, new RpcError(ErrorCodes.InternalError, message));

    private long Ask(string turnId, PermissionRequest request, ShownTurn shown)
    {
        List<PermissionOption> options = [new(PermissionReplies.Once, "Allow once", "allow_once")];
        // What is asked every time cannot be allowed for good.
        if (request.Always.Count > 0 && request.Rule is null)
            options.Add(new(PermissionReplies.Always, $"Always allow {request.Permission}: {string.Join(", ", request.Always)}", "allow_always"));
        options.Add(new(PermissionReplies.Reject, "Reject", "reject_once"));

        return client.Ask(
            new PermissionParams(id, request.Title, request.Summary, new ToolCallSubject(new SubjectCall(shown.CallId(request.CallId), ShownTurn.Diff(request.Edits))), options),
            chosen =>
            {
                // Only an option that was offered allows anything.
                var reply = options.Any(o => o.OptionId == chosen) ? chosen! : PermissionReplies.Reject;
                _ = Try(harness.ReplyAsync(turnId, request.RequestId, reply, stopping));
            });
    }

    private async Task TellTitleAsync(CancellationToken ct)
    {
        if ((await harness.ConversationsAsync(ct)).FirstOrDefault(c => c.Id == id) is { } info && info.Title != _title)
            Tell(new SessionInfoUpdate(_title = info.Title, info.LastActivityAt));
    }

    private void Tell(SessionUpdate update) => client.Tell(id, update);

    private static async Task Try(Task work)
    {
        try
        {
            await work;
        }
        catch (HarnessException ex)
        {
            Log.Write($"The harness refused: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
    }
}
