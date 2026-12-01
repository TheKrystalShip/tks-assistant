using System.Collections.Concurrent;
using System.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What opening a turn needs.</summary>
internal sealed record StartTurn(
    PluginPerson Person,
    string ConversationId,
    string MessageId,
    string Prompt,
    bool VoiceStyle,
    IReadOnlyList<ContextBlock> Context,
    bool Speak = false,
    string SpeechFormat = SpeechFormats.Wav,
    IReadOnlyList<QuestionAnswer>? Answers = null,
    IReadOnlyList<string>? Attachments = null,
    string? TimeZone = null,
    string? ClientProfileHash = null,
    IReadOnlyList<ContextBlock>? ClientContext = null,
    IReadOnlyList<PermissionRule>? ClientRules = null,
    bool? Think = null,
    bool Resume = false,
    bool Continue = false,
    string? Delivery = null,
    string? InputId = null);

/// <summary>A turn the plugin opened and holds the stream of.</summary>
internal sealed class ActiveTurn(PluginPerson person, string conversationId, (string Subject, string MessageId) key)
{
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The person the turn acts for: the one who started it, renewed with a fresh token when the one it started with
    /// runs out (<see cref="IPersonCredentials"/>).
    /// </summary>
    public PluginPerson Person { get; set; } = person;

    public string ConversationId { get; } = conversationId;

    public (string Subject, string MessageId) Key { get; } = key;

    /// <summary>
    /// The hash of the profile the person registered for this turn, whose tools the person's surface runs; null for
    /// a turn under the plugin's own profile, whose tools the plugin runs.
    /// </summary>
    public string? ClientProfileHash { get; init; }

    /// <summary>Whether the turn's tools run on the person's surface.</summary>
    public bool ClientTools => ClientProfileHash is not null;

    /// <summary>
    /// Whether the plugin read the turn again from the harness (after it restarted, say) for a person it holds no
    /// session for, so its calls cannot act as them and are answered as failures.
    /// </summary>
    public bool Unheld { get; init; }

    /// <summary>The harness's id for the turn; empty until <c>turn.admitted</c>.</summary>
    public string TurnId { get; set; } = "";

    /// <summary>Whether a person started the turn, as <c>turn.admitted</c> says; true until it does.</summary>
    public bool Attended { get; set; } = true;

    /// <summary>
    /// Set when the message opened no turn: the conversation's inbox holds it (<c>input.held</c>), for the running turn
    /// named there, or for a turn of its own after it. Nothing of the plugin's runs for it until that turn does.
    /// </summary>
    public InputHeldFrame? Held { get; set; }

    /// <summary>Cancelled when the turn is over, however it ended; every running tool of the turn runs under it.</summary>
    public CancellationTokenSource Lifetime { get; } = new();

    public TaskCompletionSource<string> Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TurnFinalFrame? Final { get; set; }

    public TurnErrorFrame? Failure { get; set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public bool Ended => EndedAt is not null;

    /// <summary>Completes when the turn ended and its running tools were cancelled and awaited.</summary>
    public Task Completion => _completed.Task;

    public void End(DateTimeOffset at)
    {
        EndedAt = at;
        _completed.TrySetResult();
    }
}

/// <summary>
/// The turns a plugin has opened. Each has a pump that holds the harness stream for the turn's whole
/// life: it answers <c>tool.called</c> frames by running the tool and posting the result, and it ends
/// the turn's tools when the turn ends. A person's own stream is a second attachment to the harness's
/// log (<see cref="HarnessClient.ReattachAsync"/>), so a person who leaves or reconnects never
/// interrupts a tool, and what they miss is replayed.
/// </summary>
internal sealed class PluginTurns
{
    private readonly HarnessClient _harness;
    private readonly PluginRegistration _registration;
    private readonly Dictionary<string, IPluginTool> _tools;
    private readonly AssistantPluginOptions _options;
    private readonly ConfirmationBook _confirmations;
    private readonly CardSerializer _cards;
    private readonly TimeProvider _clock;
    private readonly ILogger<PluginTurns> _logger;
    private readonly ConcurrentDictionary<string, ActiveTurn> _byId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string, string), ActiveTurn> _byMessage = new();
    private readonly ConcurrentDictionary<(string TurnId, string CallId), byte> _started = new();
    private readonly ITurnVerifier? _verifier;
    private readonly PluginAsks _asks;
    private readonly AskNotifier _askNotifier;
    private readonly ITurnRules _rules;
    private readonly TurnEndNotifier _ended;
    private readonly IPersonCredentials _credentials;

    public PluginTurns(
        HarnessClient harness, PluginRegistration registration, IEnumerable<IPluginTool> tools,
        IOptions<AssistantPluginOptions> options, ConfirmationBook confirmations, TimeProvider clock,
        ILogger<PluginTurns> logger, IEnumerable<CardContext> cardContexts, IEnumerable<ITurnVerifier> verifiers,
        PluginAsks asks, AskNotifier askNotifier, ITurnRules rules, TurnEndNotifier ended, IPersonCredentials credentials)
    {
        _ended = ended;
        _credentials = credentials;
        _asks = asks;
        _askNotifier = askNotifier;
        _rules = rules;
        _verifier = verifiers.LastOrDefault();
        _confirmations = confirmations;
        _cards = new CardSerializer(cardContexts.Select(c => c.Context));
        _harness = harness;
        _registration = registration;
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _options = options.Value;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The turn <paramref name="turnId"/> of <paramref name="subject"/>; null for another person's, an unknown or an expired one.</summary>
    public ActiveTurn? Find(string turnId, string subject) =>
        _byId.TryGetValue(turnId, out var turn) && turn.Person.Subject == subject ? turn : null;

    /// <summary>
    /// Opens a turn and returns once the harness admitted it. A message id the person already used
    /// returns the turn it opened.
    /// </summary>
    /// <exception cref="HarnessException">The harness refused the turn or could not be reached.</exception>
    public async Task<ActiveTurn> StartAsync(StartTurn start, CancellationToken cancellationToken)
    {
        Prune();

        var key = (start.Person.Subject, start.MessageId);
        var created = new ActiveTurn(start.Person, start.ConversationId, key) { ClientProfileHash = start.ClientProfileHash };
        var turn = _byMessage.GetOrAdd(key, created);
        if (!ReferenceEquals(turn, created))
        {
            created.Lifetime.Dispose();
            await turn.Admitted.Task.WaitAsync(cancellationToken);
            return turn;
        }

        var request = new TurnRequest
        {
            MessageId = start.MessageId,
            ConversationId = start.ConversationId,
            Person = new TurnPerson { Subject = start.Person.Subject, DisplayName = start.Person.DisplayName },
            Prompt = start.Prompt,
            Resume = start.Resume,
            Continue = start.Continue,
            Answers = start.Answers,
            Attachments = start.Attachments,
            // A client's rules come last and are deny rules only, so they narrow what the plugin and the person decide.
            Rules = [.. await RulesAsync(start.Person, cancellationToken), .. start.ClientRules ?? []],
            Context = [.. start.Context, .. start.ClientContext ?? []],
            Switches = new TurnSwitches { VoiceStyle = start.VoiceStyle ? true : null, Think = start.Think },
            Speak = start.Speak,
            SpeechFormat = start.SpeechFormat,
            TimeZone = start.TimeZone,
            Delivery = start.Delivery,
            InputId = start.InputId,
        };

        var opened = false;
        try
        {
            // A profile the person registered is theirs to keep registered: a harness that no longer holds it
            // refuses the turn, and the person registers it again.
            HarnessFrameStream stream;
            if (start.ClientProfileHash is { } clientHash)
            {
                request.ProfileHash = clientHash;
                stream = await _harness.OpenTurnAsync(request, turn.Lifetime.Token);
            }
            else
            {
                stream = await _registration.WithProfileAsync(
                    hash =>
                    {
                        request.ProfileHash = hash;
                        return _harness.OpenTurnAsync(request, turn.Lifetime.Token);
                    },
                    cancellationToken);
            }

            opened = true;
            _ = Task.Run(() => PumpAsync(turn, stream), CancellationToken.None);
            // The person's own token is the proof they handed the work over: the assistant's session for them is taken
            // or renewed with it, so the turn can act for them after it runs out.
            if (start.ClientProfileHash is null)
                _credentials.Started(start.Person);
            await turn.Admitted.Task.WaitAsync(cancellationToken);
            return turn;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A caller that goes away leaves an opened turn running: it belongs to its conversation, not the caller.
            if (!opened)
            {
                turn.Admitted.TrySetCanceled(cancellationToken);
                Forget(turn);
            }

            throw;
        }
        catch (Exception ex)
        {
            turn.Admitted.TrySetException(ex);
            Forget(turn);
            throw;
        }
    }

    /// <summary>Raised when a turn of the plugin's own profile ends, which is when its conversation's queued input is due.</summary>
    public event Action? TurnEnded;

    /// <summary>Whether this process holds a reader of turn <paramref name="turnId"/>.</summary>
    public bool Holds(string turnId) => _byId.ContainsKey(turnId);

    /// <summary>
    /// Reads a running turn of the plugin's again, one this process holds no reader of (it started after the turn did),
    /// and runs its tools as <paramref name="person"/>. With no person held, the turn's calls are answered as failures
    /// the model reads, saying the assistant cannot act for them until they come back.
    /// </summary>
    public void Adopt(WorkTurn work, PluginPerson? person)
    {
        Prune();
        var key = (work.Subject, "read-again:" + work.TurnId);
        var turn = new ActiveTurn(person ?? new PluginPerson(work.Subject, work.DisplayName), work.ConversationId, key)
        {
            TurnId = work.TurnId,
            Unheld = person is null,
        };
        if (!_byId.TryAdd(work.TurnId, turn))
        {
            turn.Lifetime.Dispose();
            return;
        }

        _byMessage[key] = turn;
        turn.Admitted.TrySetResult(work.TurnId);
        _ = Task.Run(async () =>
        {
            HarnessFrameStream stream;
            try
            {
                stream = await _harness.ReattachForToolsAsync(work.TurnId, 0, turn.Lifetime.Token);
            }
            catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
            {
                _logger.LogWarning("Reading turn {Turn} again failed: {Reason}", work.TurnId, ex.Message);
                Forget(turn);
                turn.End(_clock.GetUtcNow());
                return;
            }

            _logger.LogInformation("Reading turn {Turn} of {Subject} again{Unheld}", work.TurnId, work.Subject,
                person is null ? ", holding no session to act for them" : "");
            await PumpAsync(turn, stream);
        }, CancellationToken.None);
    }

    /// <summary>Ends a turn at the harness and cancels the tools it is running. A turn already over is left as it is.</summary>
    public async Task CancelAsync(ActiveTurn turn)
    {
        if (turn.TurnId.Length > 0 && !turn.Ended)
        {
            try
            {
                await _harness.CancelTurnAsync(turn.TurnId);
            }
            catch (HarnessException ex)
            {
                _logger.LogDebug("Cancelling turn {Turn} at the harness failed: {Error}", turn.TurnId, ex.Error);
            }
        }

        if (!turn.Lifetime.IsCancellationRequested)
            await turn.Lifetime.CancelAsync();
    }

    private async Task PumpAsync(ActiveTurn turn, HarnessFrameStream stream)
    {
        var running = new List<Task>();
        var attempts = 0;
        long cursor = 0;
        try
        {
            while (true)
            {
                try
                {
                    await foreach (var frame in stream.ReadAsync(turn.Lifetime.Token))
                    {
                        cursor = Math.Max(cursor, frame.Seq);
                        switch (frame)
                        {
                            case InputHeldFrame held:
                                // The message opened no turn: the turn it waits for is read by whoever opened that one, and
                                // its message id is free for the turn that delivers it, which the inbox holds it for.
                                turn.Held = held;
                                Forget(turn);
                                turn.Admitted.TrySetResult(held.TurnId);
                                return;
                            case TurnAdmittedFrame admitted:
                                turn.TurnId = admitted.TurnId;
                                turn.Attended = admitted.Unattended != true;
                                _byId[admitted.TurnId] = turn;
                                turn.Admitted.TrySetResult(admitted.TurnId);
                                break;
                            case ToolCalledFrame call when !turn.ClientTools:
                                lock (running)
                                    running.Add(Task.Run(() => RunToolAsync(turn, call), CancellationToken.None));
                                break;
                            case VerifyCalledFrame verify:
                                lock (running)
                                    running.Add(Task.Run(() => VerifyAsync(turn, verify), CancellationToken.None));
                                break;
                            case PermissionAskedFrame asked:
                                _asks.Asked(turn.Person, turn.TurnId, turn.ConversationId, asked.Request);
                                break;
                            case PermissionRepliedFrame replied:
                                if (_asks.Replied(turn.TurnId, replied) is { } settled)
                                    _ = _askNotifier.SettledAsync(settled);
                                break;
                            case TurnFinalFrame final:
                                turn.Final = final;
                                break;
                            case TurnErrorFrame error:
                                turn.Failure = error;
                                break;
                        }

                        if (turn.Final is not null || turn.Failure is not null)
                            return;
                    }
                }
                catch (OperationCanceledException) when (turn.Lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException ex)
                {
                    _logger.LogDebug("The stream of turn {Turn} broke: {Reason}", turn.TurnId, ex.Message);
                }

                await stream.DisposeAsync();
                if (turn.TurnId.Length == 0 || ++attempts > _options.ReattachAttempts)
                {
                    turn.Failure = new TurnErrorFrame { Code = "assistant_failed", Message = "The connection to the assistant was lost." };
                    return;
                }

                try
                {
                    await Task.Delay(_options.ReattachDelay * Math.Pow(2, attempts - 1), turn.Lifetime.Token);
                    stream = await _harness.ReattachForToolsAsync(turn.TurnId, cursor, turn.Lifetime.Token);
                }
                catch (OperationCanceledException) when (turn.Lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (HarnessException ex)
                {
                    _logger.LogWarning("Reattaching to turn {Turn} failed: {Error}", turn.TurnId, ex.Error);
                    turn.Failure = new TurnErrorFrame { Code = "assistant_failed", Message = "The connection to the assistant was lost." };
                    return;
                }
            }
        }
        finally
        {
            turn.Admitted.TrySetException(new HarnessException(0, HarnessException.Unreachable, "the turn ended before it was admitted"));
            foreach (var lapsed in _asks.Ended(turn.TurnId))
                _ = _askNotifier.SettledAsync(lapsed);
            await turn.Lifetime.CancelAsync();
            Task[] pending;
            lock (running)
                pending = [.. running];
            await Task.WhenAll(pending);
            await stream.DisposeAsync();
            if (turn.Held is null)
            {
                // Told before the turn counts as over, so whoever waits on it finds the notice made.
                await _ended.EndedAsync(turn);
                // A turn's end is when what its conversation queued comes due.
                if (!turn.ClientTools)
                    TurnEnded?.Invoke();
            }

            turn.End(_clock.GetUtcNow());
        }
    }

    /// <summary>
    /// Claims a call for this process. False when the process already started it, which is what a
    /// duplicate frame (a reattach, a second pump of the same turn) comes to.
    /// </summary>
    internal bool TryBegin(string turnId, string callId) => _started.TryAdd((turnId, callId), 0);

    /// <summary>
    /// Whether the harness still waits on the call. A frame read from a replayed backlog (a reattach, or
    /// a message id re-admitted after the plugin restarted) can name a call that was answered or timed
    /// out, and running it again would do the tool's work twice.
    /// </summary>
    private async Task<bool?> IsPendingAsync(ActiveTurn turn, ToolCalledFrame call)
    {
        try
        {
            var pending = await _harness.PendingAsync(turn.TurnId, turn.Lifetime.Token);
            return pending.Calls.Any(c => c.CallId == call.CallId);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.TurnUnknown)
        {
            return false;
        }
        catch (HarnessException ex)
        {
            _logger.LogWarning("Could not ask which calls of turn {Turn} are pending: {Error}", turn.TurnId, ex.Error);
            return null;
        }
    }

    /// <summary>
    /// Runs a wake's check: the named tool, a read tool of the profile, as <paramref name="person"/>, outside any turn. A
    /// check that asks is refused, since nobody answers it. Answers the result's text and whether the call failed.
    /// </summary>
    internal async Task<(string Text, bool Failed)> CheckAsync(
        PluginPerson person, string conversationId, WorkCheck check, CancellationToken cancellationToken)
    {
        if (!_tools.TryGetValue(check.Tool, out var tool)
            || _registration.Profile.Tools.FirstOrDefault(t => t.Name == check.Tool) is not { Class: ToolClasses.Read })
            return ($"{check.Tool} is not a read tool of this assistant.", true);
        try
        {
            person = await _credentials.CurrentAsync(person, cancellationToken);
            var context = new PluginToolContext(
                person, conversationId, "", "check_" + Guid.NewGuid().ToString("N"), check.Tool,
                (_, _) => Task.CompletedTask, _confirmations, cancellationToken, _logger, _cards,
                (_, _) => Task.FromResult(new PermissionAnswer(false, PermissionActions.Deny, person)), attended: false);
            var result = await tool.ExecuteAsync(check.Arguments, context);
            return (result.Text, result.IsError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ($"The check could not run: {ex.Message}", true);
        }
    }

    private async Task RunToolAsync(ActiveTurn turn, ToolCalledFrame call)
    {
        if (!TryBegin(turn.TurnId, call.CallId))
            return;

        // A call the harness no longer lists is not run. When the harness cannot say, a tool that may be
        // replayed runs and one that may not (a tool that acts, or the delivery of answers) is refused: it
        // never runs twice.
        var pending = await IsPendingAsync(turn, call);
        if (pending == false)
            return;
        if (pending is null && (call.Answers is not null
            || _registration.Profile.Tools.FirstOrDefault(t => t.Name == call.Tool) is { MayReplay: false }))
        {
            await PostUnconfirmedAsync(turn, call);
            return;
        }

        var token = turn.Lifetime.Token;
        var timer = Stopwatch.StartNew();
        ToolResultPost post;
        try
        {
            turn.Person = await _credentials.CurrentAsync(turn.Person, token);
            if (turn.Unheld)
                post = new ToolResultPost
                {
                    Text = $"The {call.Tool} call cannot act for {turn.Person.DisplayName}: the assistant holds no sign-in of "
                        + "theirs. Nothing was done. Tell them it will go on when they write again.",
                    IsError = true,
                };
            else if (!_tools.TryGetValue(call.Tool, out var tool))
            {
                post = new ToolResultPost { Text = $"The {call.Tool} tool is not available.", IsError = true };
            }
            else
            {
                var context = new PluginToolContext(
                    turn.Person, turn.ConversationId, turn.TurnId, call.CallId, call.Tool,
                    (text, ct) => ProgressAsync(turn, call, text, ct), _confirmations, token, _logger, _cards,
                    (ask, ct) => AskAsync(turn, call, ask, ct), turn.Attended);
                var result = call.Answers is { } answers
                    ? await tool.AnswerAsync(call.Resume, answers, context)
                    : await tool.ExecuteAsync(call.Arguments, context);

                // A result that failed made no change, whatever the tool held on the way.
                if (result is { IsError: true, Pending: { } abandoned })
                    _confirmations.Discard(abandoned.Handle);
                post = new ToolResultPost
                {
                    Text = result.Text,
                    Card = result.Card,
                    Outcome = result.Outcome,
                    IsError = result.IsError,
                    Terminate = result.Terminate,
                    Pending = result.IsError ? null : result.Pending,
                    Ask = result.IsError ? null : result.Ask,
                };
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (PermissionRefusal refused)
        {
            post = new ToolResultPost { Text = $"The {call.Tool} call was not allowed ({refused.Reply}).", IsError = true };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The {Tool} tool failed on turn {Turn}", call.Tool, turn.TurnId);
            post = new ToolResultPost { Text = $"The {call.Tool} tool failed unexpectedly.", IsError = true };
        }

        post.DurationMs = timer.ElapsedMilliseconds;
        try
        {
            await _harness.PostToolResultAsync(turn.TurnId, call.CallId, post, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Discard(post);
        }
        catch (HarnessException ex) when (post.Pending is not null && ex.Error == HarnessErrors.BadRequest)
        {
            // The harness refused the change itself (a tool whose profile class is not reversible, say). The
            // call is still waiting, so it is answered with a failure the model can read rather than left
            // to time out.
            _logger.LogError("The change of the {Tool} tool on turn {Turn} was refused: {Error}", call.Tool, turn.TurnId, ex.Message);
            Discard(post);
            await PostRefusedChangeAsync(turn, call, token);
        }
        catch (HarnessException ex)
        {
            // A call the harness already closed (timed out, or its turn ended) has no one left to answer to.
            _logger.LogWarning("The {Tool} result of turn {Turn} was not taken: {Error}", call.Tool, turn.TurnId, ex.Error);
            Discard(post);
        }
    }

    /// <summary>
    /// Answers a <c>verify.called</c> with the verifier's note, or with no text when it has none, fails or the
    /// plugin registered none. A replayed ask the harness already closed is refused there, and nothing follows.
    /// </summary>
    private async Task VerifyAsync(ActiveTurn turn, VerifyCalledFrame verify)
    {
        if (!TryBegin(turn.TurnId, verify.CallId))
            return;

        var token = turn.Lifetime.Token;
        string? note = null;
        try
        {
            if (_verifier is not null && !turn.ClientTools)
            {
                turn.Person = await _credentials.CurrentAsync(turn.Person, token);
                note = await _verifier.VerifyAsync(
                    new TurnVerificationRequest(turn.Person, turn.ConversationId, verify.Calls, verify.Reply, verify.Attempt), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The verifier failed on turn {Turn}", turn.TurnId);
        }

        try
        {
            await _harness.PostToolResultAsync(turn.TurnId, verify.CallId, new ToolResultPost { Text = note ?? "" }, token);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            _logger.LogDebug("The verification answer of turn {Turn} was not taken", turn.TurnId);
        }
    }

    private async Task PostRefusedChangeAsync(ActiveTurn turn, ToolCalledFrame call, CancellationToken token)
    {
        try
        {
            await _harness.PostToolResultAsync(
                turn.TurnId, call.CallId,
                new ToolResultPost { Text = $"The {call.Tool} tool could not record that change.", IsError = true },
                token);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            _logger.LogWarning("The refusal of the {Tool} change on turn {Turn} was dropped", call.Tool, turn.TurnId);
        }
    }

    // A change the harness did not take was shown to nobody, so nothing is left to undo.
    private void Discard(ToolResultPost post)
    {
        if (post.Pending is not null)
            _confirmations.Discard(post.Pending.Handle);
    }

    private async Task PostUnconfirmedAsync(ActiveTurn turn, ToolCalledFrame call)
    {
        var refusal = new ToolResultPost
        {
            Text = $"The {call.Tool} call could not be checked as still waiting, so it was not run.",
            IsError = true,
        };
        try
        {
            await _harness.PostToolResultAsync(turn.TurnId, call.CallId, refusal, turn.Lifetime.Token);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            // The answer cannot be posted either; the harness answers the call itself when it times out.
            _logger.LogWarning("The unconfirmed {Tool} call of turn {Turn} was dropped", call.Tool, turn.TurnId);
        }
    }

    // The rules a person's turn is sent with: whether the harness may draw for them, and the plugin's own.
    private async Task<IReadOnlyList<PermissionRule>> RulesAsync(PluginPerson person, CancellationToken cancellationToken)
    {
        var drawing = PluginCapabilities.Allows(_options, person, HarnessCapabilities.Images)
            ? PermissionActions.Allow
            : PermissionActions.Deny;
        return
        [
            new PermissionRule { Permission = "generate_image", Pattern = "*", Action = drawing },
            .. await _rules.RulesAsync(person, cancellationToken),
        ];
    }

    // A running call's ask: the harness's decision, and for one put to the person, the reply on the turn's
    // stream, with the person who answered.
    private async Task<PermissionAnswer> AskAsync(ActiveTurn turn, ToolCalledFrame call, PermissionAsk ask, CancellationToken cancellationToken)
    {
        var replied = _asks.WaitFor(turn.TurnId, call.CallId);
        try
        {
            var decision = await _harness.AskPermissionAsync(
                turn.TurnId, call.CallId,
                new PermissionAskPost
                {
                    Permission = ask.Permission,
                    Patterns = ask.Patterns,
                    Always = ask.Always,
                    Title = ask.Title,
                    Summary = ask.Summary,
                    Edits = ask.Edits,
                    Notification = ask.Notification,
                },
                cancellationToken);
            if (decision.Effect == PermissionActions.Allow)
                return new PermissionAnswer(true, PermissionActions.Allow, turn.Person);
            if (decision.Effect != PermissionActions.Ask)
                return new PermissionAnswer(false, PermissionActions.Deny, turn.Person);

            var reply = await replied.WaitAsync(cancellationToken);
            var granted = reply.Reply is PermissionReplies.Once or PermissionReplies.Always;
            return new PermissionAnswer(granted, reply.Reply, _asks.AnswererOf(decision.RequestId) ?? turn.Person);
        }
        finally
        {
            _asks.StopWaiting(turn.TurnId, call.CallId);
        }
    }

    private async Task ProgressAsync(ActiveTurn turn, ToolCalledFrame call, string text, CancellationToken cancellationToken)
    {
        try
        {
            await _harness.PostToolProgressAsync(turn.TurnId, call.CallId, text, cancellationToken);
        }
        catch (HarnessException ex)
        {
            _logger.LogDebug("Progress on {Tool} of turn {Turn} was not taken: {Error}", call.Tool, turn.TurnId, ex.Error);
        }
    }

    private void Forget(ActiveTurn turn)
    {
        _byMessage.TryRemove(new KeyValuePair<(string, string), ActiveTurn>(turn.Key, turn));
        if (turn.TurnId.Length > 0)
        {
            _byId.TryRemove(new KeyValuePair<string, ActiveTurn>(turn.TurnId, turn));
            foreach (var key in _started.Keys.Where(k => k.TurnId == turn.TurnId))
                _started.TryRemove(key, out _);
        }
    }

    private void Prune()
    {
        var cutoff = _clock.GetUtcNow() - _options.TurnRetention;
        foreach (var turn in _byMessage.Values)
        {
            if (turn.EndedAt is { } ended && ended < cutoff)
            {
                Forget(turn);
                turn.Lifetime.Dispose();
            }
        }
    }
}
