using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Harness.Acp;

/// <summary>What the harness did not do for the person, and why.</summary>
internal sealed class RefusedException(HarnessError refusal)
    : Exception(refusal.Message is { Length: > 0 } message ? $"{refusal.Error}: {message}" : refusal.Error)
{
    public HarnessError Refusal { get; } = refusal;
}

/// <summary>What became of a message.</summary>
/// <param name="TurnId">The turn it opened, or for one that is held the turn at work in its conversation, if there is one.</param>
/// <param name="Held">Whether it waits in the conversation's inbox.</param>
internal sealed record SentMessage(string? TurnId, bool Held = false);

/// <summary>The harness as one person of one agent: all that an agent of the protocol asks. A refusal is a <see cref="RefusedException"/>.</summary>
internal interface IPersonHarness
{
    /// <summary>The person's conversations: none that is hidden, and none of a sub-agent.</summary>
    Task<IReadOnlyList<ConversationInfo>> ConversationsAsync(CancellationToken cancellationToken);

    /// <summary>One of the person's conversations, a sub-agent's included; null when it is not there.</summary>
    Task<ConversationInfo?> ConversationAsync(string conversationId, CancellationToken cancellationToken);

    Task<ConversationInfo> StartConversationAsync(CancellationToken cancellationToken);

    /// <summary>Deletes a conversation. One that is not there is left so.</summary>
    Task DeleteConversationAsync(string conversationId, CancellationToken cancellationToken);

    /// <returns>False when there is none.</returns>
    Task<bool> NameConversationAsync(string conversationId, string title, CancellationToken cancellationToken);

    // ---- what runs beside a turn --------------------------------------------------------------

    Task<IReadOnlyList<ShellCommandInfo>> CommandsOfAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>What a command printed from a point on; null when nothing of it is kept.</summary>
    Task<ShellOutputPart?> OutputAsync(string conversationId, string commandId, long after, CancellationToken cancellationToken);

    /// <returns>False when it does not run.</returns>
    Task<bool> StopCommandAsync(string conversationId, string commandId, CancellationToken cancellationToken);

    Task<IReadOnlyList<MonitorInfo>> MonitorsAsync(string conversationId, CancellationToken cancellationToken);

    /// <returns>False when it does not stand.</returns>
    Task<bool> StopMonitorAsync(string monitorId, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubagentInfo>> SubagentsAsync(string conversationId, CancellationToken cancellationToken);

    // ---- settings and commands ----------------------------------------------------------------

    /// <summary>How the next turn of a conversation is answered; what one begins with, when there is no such conversation.</summary>
    Task<ConversationSettings> SettingsAsync(string conversationId, CancellationToken cancellationToken);

    /// <returns>Whether it thinks from now on.</returns>
    Task<bool> ThinkAsync(string conversationId, bool on, CancellationToken cancellationToken);

    /// <returns>The settings as they stand after.</returns>
    Task<ConversationSettings> ModeAsync(string conversationId, string mode, CancellationToken cancellationToken);

    /// <returns>The settings as they stand after.</returns>
    Task<ConversationSettings> ModelAsync(string conversationId, string model, CancellationToken cancellationToken);

    /// <summary>What a conversation may be allowed to do without asking, and what it is.</summary>
    Task<IReadOnlyList<ConversationRule>> RulesAsync(string conversationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ConversationRule>> AllowAsync(string conversationId, string permission, bool allowed, CancellationToken cancellationToken);

    /// <summary>The commands the harness answers to.</summary>
    IReadOnlyList<CommandInfo> Commands { get; }

    Task<CommandResult> CommandAsync(string command, string conversationId, CancellationToken cancellationToken);

    // ---- files --------------------------------------------------------------------------------

    /// <summary>Gives the harness a file for the next message, which names it by the id that is answered.</summary>
    Task<string> UploadAsync(string file, byte[] bytes, CancellationToken cancellationToken);

    /// <summary>What a file of a conversation holds; null when it is no longer there.</summary>
    Task<byte[]?> AttachmentAsync(string conversationId, string attachmentId, CancellationToken cancellationToken);

    /// <summary>The pictures the assistant drew in a conversation that are still there, oldest first.</summary>
    Task<IReadOnlyList<ConversationImage>> PicturesAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>One of them; null when it is gone.</summary>
    Task<(byte[] Bytes, string MimeType)?> PictureAsync(string conversationId, string imageId, CancellationToken cancellationToken);

    // ---- turns --------------------------------------------------------------------------------

    /// <summary>The turns of a conversation and when each was, oldest first.</summary>
    Task<IReadOnlyList<(HistoryTurn Turn, DateTimeOffset At)>> HistoryAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>The person's turns that run or wait to, oldest first, as the events that told of their start.</summary>
    Task<IReadOnlyList<TurnStartedEvent>> RunningAsync(CancellationToken cancellationToken);

    /// <summary>Sends a message as it is asked for, as the person and with what they may do.</summary>
    Task<SentMessage> SendAsync(TurnRequest request, CancellationToken cancellationToken);

    /// <summary>Takes a waiting message out of its conversation's inbox. The person's events say whether it was still there.</summary>
    Task WithdrawAsync(string conversationId, string messageId, CancellationToken cancellationToken);

    /// <summary>Stops a turn. One that has ended is left as it is.</summary>
    Task CancelTurnAsync(string turnId, CancellationToken cancellationToken);

    /// <param name="source">Where it was answered, when that is not where the connection's opening says.</param>
    Task ReplyAsync(string turnId, string requestId, string reply, CancellationToken cancellationToken, string? words = null, string? source = null);

    /// <summary>What a turn did, from its opening to its end. It ends without one when the harness holds the turn no longer.</summary>
    IAsyncEnumerable<TurnEvent> FollowTurnAsync(string turnId, CancellationToken cancellationToken);

    // ---- the person ---------------------------------------------------------------------------

    /// <summary>What happens to the person, beginning with what is kept of the past, for as long as it is read.</summary>
    IAsyncEnumerable<PersonEvent> FollowPersonAsync(CancellationToken cancellationToken);

    /// <summary>How things stand with the person, and what happens to them from then on. Nothing between the two is missed.</summary>
    /// <exception cref="EventsLostException">While it is read: more happened than is kept.</exception>
    (PersonStanding Standing, IAsyncEnumerable<PersonEvent> Next) StandingOf(CancellationToken cancellationToken);

    /// <summary>Keeps a change of a conversation, or takes it back, which is done whether or not the client waits for it.</summary>
    Task<ConfirmationResolution> DecideAsync(ChangeDecision decision);

    // ---- the voice session --------------------------------------------------------------------

    Task<VoiceSession> OpenVoiceAsync(VoiceOpen open, CancellationToken cancellationToken);

    Task<VoiceOutcome> HearAsync(VoiceUtterance said, CancellationToken cancellationToken);

    /// <summary>Closes the session. None that is open is left so.</summary>
    Task CloseVoiceAsync(CancellationToken cancellationToken);
}

/// <summary>A reader is so far behind that what it was to be given next is no longer held: it has to begin anew.</summary>
internal sealed class EventsLostException() : Exception("More happened than is kept.");

/// <summary>The harness as the person a connection was opened for.</summary>
internal sealed class PersonHarness(LocalHarness harness, string agent, AcpOpening opening, ILogger logger) : IPersonHarness, IVoiceHolder
{
    private readonly string _subject = opening.Subject;
    private readonly Lock _gate = new();
    private readonly HashSet<Reading> _readings = [];
    private AcpOpening _opening = opening;
    private bool _left;

    /// <summary>
    /// What goes with the person's next message or answer, and whether the connection stands for the person being there: both as
    /// they were said last.
    /// </summary>
    public AcpOpening Opening
    {
        get { lock (_gate) return _opening; }
        set
        {
            lock (_gate)
            {
                _opening = value;
                foreach (var reading in _readings)
                    reading.Is(surface: !value.Watches);
            }
        }
    }

    /// <summary>Whether the person is at the other end.</summary>
    public bool IsHere
    {
        get { lock (_gate) return !_left && !_opening.Watches; }
    }

    /// <summary>The connection is over.</summary>
    public void Leave()
    {
        lock (_gate)
            _left = true;
    }

    /// <summary>One log this connection reads, as a surface of the person's or as one that only watches.</summary>
    private sealed class Reading(Func<bool, IDisposable> attach, bool surface)
    {
        private IDisposable _attached = attach(surface);
        private bool _surface = surface;

        public void Is(bool surface)
        {
            if (surface == _surface)
                return;
            // Attached anew before it lets go, so the log is read by somebody throughout.
            var before = _attached;
            (_attached, _surface) = (attach(surface), surface);
            before.Dispose();
        }

        public void End() => _attached.Dispose();
    }

    public async Task<IReadOnlyList<ConversationInfo>> ConversationsAsync(CancellationToken cancellationToken) =>
        [.. (await ListAsync(cancellationToken)).Where(c => c.Subagent is null)];

    public async Task<ConversationInfo?> ConversationAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ListAsync(cancellationToken)).FirstOrDefault(c => c.Id == conversationId);

    private async Task<IReadOnlyList<ConversationInfo>> ListAsync(CancellationToken cancellationToken) =>
        (await ValueAsync(() => harness.ListConversationsAsync(agent, _subject, includeHidden: false, cancellationToken))).Conversations;

    public async Task<ConversationInfo> StartConversationAsync(CancellationToken cancellationToken) =>
        (await ValueAsync(() => harness.StartConversationAsync(agent, _subject, null, cancellationToken))).Conversation;

    public async Task DeleteConversationAsync(string conversationId, CancellationToken cancellationToken) =>
        await DoneAsync(() => harness.DeleteConversationAsync(agent, _subject, conversationId, cancellationToken));

    public Task<bool> NameConversationAsync(string conversationId, string title, CancellationToken cancellationToken) =>
        DoneAsync(() => harness.NameConversationAsync(agent, _subject, conversationId, title, cancellationToken));

    // ---- what runs beside a turn --------------------------------------------------------------

    public Task<IReadOnlyList<ShellCommandInfo>> CommandsOfAsync(string conversationId, CancellationToken cancellationToken) =>
        AskAsync(() => Task.FromResult(harness.ShellCommands(agent, _subject, conversationId).Commands));

    public Task<ShellOutputPart?> OutputAsync(string conversationId, string commandId, long after, CancellationToken cancellationToken) =>
        AskAsync(() => Task.FromResult(harness.ShellOutput(agent, _subject, conversationId, commandId, after).Value));

    public Task<bool> StopCommandAsync(string conversationId, string commandId, CancellationToken cancellationToken) =>
        DoneAsync(() => harness.StopShellCommandAsync(agent, _subject, conversationId, commandId));

    public Task<IReadOnlyList<MonitorInfo>> MonitorsAsync(string conversationId, CancellationToken cancellationToken) =>
        AskAsync(async () => (await harness.ConversationMonitorsAsync(agent, _subject, conversationId, cancellationToken)).Monitors);

    public Task<bool> StopMonitorAsync(string monitorId, CancellationToken cancellationToken) =>
        DoneAsync(() => harness.StopMonitorAsync(agent, _subject, monitorId, cancellationToken));

    public async Task<IReadOnlyList<SubagentInfo>> SubagentsAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(conversationId, cancellationToken)).Subagents;

    private Task<ConversationHistory> ReadAsync(string conversationId, CancellationToken cancellationToken) =>
        ValueAsync(() => harness.ReadConversationAsync(agent, _subject, conversationId, harness.Now, cancellationToken));

    // ---- settings and commands ----------------------------------------------------------------

    public async Task<ConversationSettings> SettingsAsync(string conversationId, CancellationToken cancellationToken) =>
        Offered(await AskAsync(() => harness.ReadSettingsAsync(agent, _subject, conversationId, cancellationToken)));

    // Who may not pick is shown the model in use as the one there is, and so can choose no other.
    private ConversationSettings Offered(ConversationSettings settings) =>
        Opening.MayPickModel ? settings : settings with { Models = [settings.Model] };

    public async Task<bool> ThinkAsync(string conversationId, bool on, CancellationToken cancellationToken) =>
        (await RunAsync(BaselineCommands.Think, conversationId, on ? ChatCommandCatalog.On : ChatCommandCatalog.Off, cancellationToken)).State ?? on;

    public Task<ConversationSettings> ModeAsync(string conversationId, string mode, CancellationToken cancellationToken) =>
        ValueAsync(() => harness.SetModeAsync(agent, _subject, conversationId, mode, cancellationToken));

    public async Task<ConversationSettings> ModelAsync(string conversationId, string model, CancellationToken cancellationToken) =>
        Offered(await ValueAsync(() => harness.SetModelAsync(agent, _subject, conversationId, model, cancellationToken)));

    public Task<IReadOnlyList<ConversationRule>> RulesAsync(string conversationId, CancellationToken cancellationToken) =>
        AskAsync(async () => (await harness.ListConversationRulesAsync(agent, _subject, conversationId, cancellationToken)).Rules);

    public async Task<IReadOnlyList<ConversationRule>> AllowAsync(
        string conversationId, string permission, bool allowed, CancellationToken cancellationToken) =>
        (await ValueAsync(() => harness.SetConversationRuleAsync(
            agent, _subject, conversationId, new ConversationRulePost { Permission = permission, Allowed = allowed }, cancellationToken))).Rules;

    public IReadOnlyList<CommandInfo> Commands => LocalHarness.Commands;

    public Task<CommandResult> CommandAsync(string command, string conversationId, CancellationToken cancellationToken) =>
        RunAsync(command, conversationId, null, cancellationToken);

    private Task<CommandResult> RunAsync(string command, string conversationId, string? argument, CancellationToken cancellationToken) =>
        ValueAsync(() => harness.RunCommandAsync(
            agent, command, new CommandRequest { Subject = _subject, ConversationId = conversationId, Argument = argument }, cancellationToken));

    // ---- files --------------------------------------------------------------------------------

    public async Task<string> UploadAsync(string file, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            return (await ValueAsync(() => harness.UploadAttachmentAsync(agent, _subject, file, bytes, cancellationToken))).Id;
        }
        finally
        {
            LargeBuffers.Release();
        }
    }

    public Task<byte[]?> AttachmentAsync(string conversationId, string attachmentId, CancellationToken cancellationToken) =>
        AskAsync(async () => (await harness.HeldAttachmentAsync(agent, _subject, conversationId, attachmentId, cancellationToken))?.Bytes);

    public Task<IReadOnlyList<ConversationImage>> PicturesAsync(string conversationId, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<ConversationImage>>(async () =>
            [.. (await harness.PicturesAsync(agent, _subject, conversationId, cancellationToken)).Images.OrderBy(i => i.CreatedAt)]);

    public Task<(byte[] Bytes, string MimeType)?> PictureAsync(string conversationId, string imageId, CancellationToken cancellationToken) =>
        AskAsync<(byte[], string)?>(async () =>
            await harness.PictureAsync(agent, _subject, conversationId, imageId, cancellationToken) is { } held ? (held.Bytes, held.MimeType) : null);

    // ---- turns --------------------------------------------------------------------------------

    public async Task<IReadOnlyList<(HistoryTurn Turn, DateTimeOffset At)>> HistoryAsync(string conversationId, CancellationToken cancellationToken) =>
        [.. (await ReadAsync(conversationId, cancellationToken)).Entries.Where(e => e.Turn is not null).Select(e => (e.Turn!, e.StartedAt ?? e.CreatedAt))];

    public Task<IReadOnlyList<TurnStartedEvent>> RunningAsync(CancellationToken cancellationToken) =>
        AskAsync(() => Task.FromResult<IReadOnlyList<TurnStartedEvent>>(
        [
            .. harness.RunningTurnsOf(agent, _subject).Turns.OrderBy(t => t.StartedAt)
                .Select(t => new TurnStartedEvent { TurnId = t.TurnId, ConversationId = t.ConversationId, Prompt = t.Prompt, StartedAt = t.StartedAt }),
        ]));

    public async Task<SentMessage> SendAsync(TurnRequest request, CancellationToken cancellationToken)
    {
        var turn = request with
        {
            Person = new TurnPerson { Subject = _subject, DisplayName = Opening.DisplayName },
            TimeZone = Opening.TimeZone,
            MayDraw = Opening.MayDraw,
            MayManageKnowledge = Opening.MayManageKnowledge,
        };
        var started = await ValueAsync(() => harness.StartTurnAsync(agent, turn, cancellationToken));
        return new SentMessage(started.TurnId is { Length: > 0 } turnId ? turnId : null, started.Held is not null);
    }

    public Task WithdrawAsync(string conversationId, string messageId, CancellationToken cancellationToken) => AskAsync(() =>
    {
        if (harness.InboxOf(agent, _subject, conversationId).Inputs.FirstOrDefault(i => i.MessageId == messageId) is { } input)
            harness.CancelInput(agent, _subject, conversationId, input.InputId);
        return Task.FromResult(true);
    });

    public Task CancelTurnAsync(string turnId, CancellationToken cancellationToken) => AskAsync(() =>
    {
        harness.FindOf(agent, _subject, turnId)?.Cancel();
        return Task.FromResult(true);
    });

    public Task ReplyAsync(string turnId, string requestId, string reply, CancellationToken cancellationToken, string? words = null, string? source = null) =>
        AskAsync(async () => await harness.ReplyAsync(
            agent, _subject, turnId, requestId, new PermissionReplyPost { Reply = reply, Message = words, Source = source ?? Opening.Source }, cancellationToken) is { } refusal
                ? throw new RefusedException(refusal)
                : true);

    public async IAsyncEnumerable<TurnEvent> FollowTurnAsync(string turnId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (harness.FindOf(agent, _subject, turnId) is not { } turn)
            yield break;
        await foreach (var did in FollowAsync(turn.Log, 0, whole: false, cancellationToken))
        {
            yield return did;
            if (did is TurnOver)
                yield break;
        }
    }

    // ---- the person ---------------------------------------------------------------------------

    public IAsyncEnumerable<PersonEvent> FollowPersonAsync(CancellationToken cancellationToken) =>
        FollowAsync(harness.EventsOf(agent, _subject), 0, whole: false, cancellationToken);

    public (PersonStanding Standing, IAsyncEnumerable<PersonEvent> Next) StandingOf(CancellationToken cancellationToken)
    {
        // The place in the log comes first, so what happens while the rest is read is told after it, though the rest may hold it too.
        var log = harness.EventsOf(agent, _subject);
        var from = log.Last;
        var standing = new PersonStanding
        {
            Turns = harness.RunningTurnsOf(agent, _subject).Turns,
            Asks = harness.WaitingAsksOf(agent, _subject),
            Voice = harness.Voice?.Get(agent, _subject),
        };
        return (standing, FollowAsync(log, from, whole: true, cancellationToken));
    }

    /// <param name="whole">Whether nothing may be missing between one event and the next. What begins with the past begins with what is kept of it.</param>
    private async IAsyncEnumerable<T> FollowAsync<T>(EventLog<T> log, long after, bool whole, [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : class
    {
        Reading reading;
        lock (_gate)
            _readings.Add(reading = new Reading(log.Attach, surface: !_opening.Watches));
        try
        {
            while (true)
            {
                var read = log.Read(after);
                if (read.Lost && whole)
                    throw new EventsLostException();
                foreach (var happened in read.Events)
                    yield return happened;
                after = read.At;
                if (read.Ended)
                    yield break;
                await read.Changed.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            lock (_gate)
            {
                _readings.Remove(reading);
                reading.End();
            }
        }
    }

    public Task<ConfirmationResolution> DecideAsync(ChangeDecision decision) => ValueAsync(() => harness.DecideChangeAsync(
        agent, _subject, decision.ConversationId, decision.Handle, decision.Decision, CancellationToken.None, Opening.TimeZone));

    // ---- the voice session --------------------------------------------------------------------

    private VoiceDesk Voice => harness.Voice ?? throw new RefusedException(new HarnessError { Error = HarnessErrors.VoiceClosed });

    public Task<VoiceSession> OpenVoiceAsync(VoiceOpen open, CancellationToken cancellationToken) =>
        ValueAsync(() => Voice.OpenAsync(agent, _subject, open, this, cancellationToken));

    public Task<VoiceOutcome> HearAsync(VoiceUtterance said, CancellationToken cancellationToken) =>
        ValueAsync(() => Voice.HearAsync(agent, _subject, said, this, cancellationToken));

    public Task CloseVoiceAsync(CancellationToken cancellationToken) => AskAsync(() => Task.FromResult(Voice.Close(agent, _subject)));

    // ---- asking -------------------------------------------------------------------------------

    // Off the caller's thread, which may hold a session's lock. What goes wrong inside is a refusal like any other, so one
    // request of one person's fails and nothing else does.
    private async Task<T> AskAsync<T>(Func<Task<T>> ask)
    {
        try
        {
            return await Task.Run(ask, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not (RefusedException or OperationCanceledException))
        {
            logger.LogError(ex, "A request over the Agent Client Protocol failed for {Agent}", agent);
            throw new RefusedException(new HarnessError { Error = "failed" });
        }
    }

    private async Task<T> ValueAsync<T>(Func<Task<Harness.Answer<T>>> ask) where T : class
    {
        var answer = await AskAsync(ask);
        return answer.Refusal is { } refusal ? throw new RefusedException(refusal) : answer.Value!;
    }

    // Answers whether what it acts on is there.
    private async Task<bool> DoneAsync(Func<Task<HarnessError?>> act) => await AskAsync(act) switch
    {
        null => true,
        { Error: HarnessErrors.NotFound } => false,
        var refusal => throw new RefusedException(refusal),
    };
}
