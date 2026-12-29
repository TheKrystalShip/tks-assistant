using System.Globalization;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Events;
using TheKrystalShip.Harness.Subagents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Attachments;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;
using BranchOutcome = TheKrystalShip.Llm.Models.BranchOutcome;
using ConversationTitle = TheKrystalShip.Llm.Models.ConversationTitle;
using TurnFeedbackRating = TheKrystalShip.Llm.Models.TurnFeedbackRating;
using PersonFactRecord = TheKrystalShip.Llm.Models.PersonFactRecord;
using TurnAttachment = TheKrystalShip.Llm.Models.TurnAttachment;

namespace TheKrystalShip.Harness;

/// <summary>What taking a message came to: the turn it started, or the turn that takes it when the inbox holds it (<paramref name="Held"/>).</summary>
public sealed record TurnStart(string TurnId, HeldInput? Held);

/// <summary>
/// A message its conversation's inbox holds: it was sent while a turn runs there, or while reports of its sub-agents wait to be told,
/// whose turn the message starts and then waits for.
/// </summary>
/// <param name="InputId">Its id in the inbox, by which it is changed and cancelled.</param>
/// <param name="Delivery">One of <see cref="InputDeliveries"/>.</param>
/// <param name="TurnId">The turn that runs there. A steer is delivered into it; a queued message has a turn of its own after it.</param>
public sealed record HeldInput(string InputId, string Delivery, string TurnId);

/// <summary>A conversation that was asked for, and whether it was brought into being now.</summary>
public sealed record ConversationStart(ConversationInfo Conversation, bool Created);

/// <summary>
/// What a plugin does with the harness (<c>docs/harness-protocol.md</c>), called in process: register a
/// profile, start a turn, follow its frames, answer its calls and their asks, cancel it, compact a
/// conversation. Every transport goes through here: the HTTP routes, and a host that embeds the core.
/// Answers are the contract's types; a refusal is a <see cref="HarnessError"/> with the protocol's code.
/// </summary>
public sealed partial class LocalHarness
{
    /// <summary>The longest feedback a person may write with an answer to an ask.</summary>
    public const int MaxReplyMessage = 4000;

    /// <summary>The longest note a person may leave with a thumbs-down.</summary>
    public const int MaxFeedbackNote = 2000;

    private readonly Holdings.HoldingsStore? _holdings;
    private readonly Holdings.IHoldingRules _holdingRules;
    private readonly ImageService? _drawings;
    private readonly ProfileRegistry _registry;
    private readonly MemoryReading _reading;
    private readonly MemoryProposals _proposals;
    private readonly ProfileWarmer _warmer;
    private readonly TurnManager _turns;
    private readonly SubagentBook _subagents;
    private readonly NoticeBook _notices;
    private readonly IAttachmentStore _attachments;
    private readonly IConversationStore _conversations;
    private readonly PictureReading _images;
    private readonly TokenCalibration _calibration;
    private readonly IConversationCompactor _compactor;
    private readonly PersonEvents _events;
    private readonly IMemoryStore _memories;
    private readonly MemoryOptions _memoryLimits;
    private readonly IApprovalStore _approvals;
    private readonly IPersonStore _personStore;
    private readonly PersonKnowledge _person;
    private readonly Knowledge.KnowledgeRunner _knowledgeRunner;
    private readonly Models.ModelJobCatalog _models;
    private readonly PersonOptions _personLimits;
    private readonly HarnessOptions _options;
    private readonly bool _thinkDefault;
    private readonly ModelProfileSource _profiles;
    private readonly ILogger<LocalHarness> _logger;
    private readonly IAgentTools? _agents;
    private readonly ContextBreakdowns _breakdowns;
    private readonly ConversationWarmer _conversationWarmer;
    private readonly Shell.ShellBook? _shell;

    internal LocalHarness(
        ProfileRegistry registry, ProfileWarmer warmer, TurnManager turns,
        IAttachmentStore attachments, IConversationStore conversations, PictureReading images, TokenCalibration calibration,
        IConversationCompactor compactor, PersonEvents events, IMemoryStore memories, IOptions<MemoryOptions> memoryLimits,
        IApprovalStore approvals, IPersonStore personStore, PersonKnowledge person, IOptions<PersonOptions> personLimits,
        IOptions<HarnessOptions> options, IOptions<LlmBackendOptions> backend, ModelProfileSource profile, SubagentBook subagents, NoticeBook notices, ILogger<LocalHarness> logger,
        ContextBreakdowns breakdowns, ConversationWarmer conversationWarmer, MemoryReading reading, MemoryProposals proposals,
        Models.ModelJobCatalog models, Knowledge.KnowledgeRunner knowledgeRunner, IAgentTools? agents = null, Shell.ShellBook? shell = null,
        Holdings.HoldingsStore? holdings = null, Holdings.IHoldingRules? holdingRules = null, ImageService? drawings = null,
        Past.PastIndex? pastIndex = null, Past.PastRunner? pastRunner = null, HostCalls? hostCalls = null,
        Func<Voice.VoiceDesk>? voice = null)
    {
        (_pastIndex, _pastRunner, _hostCalls, _voice) = (pastIndex, pastRunner, hostCalls, voice);
        _shell = shell;
        _holdings = holdings;
        _holdingRules = holdingRules ?? new Holdings.NoHoldingRules();
        _drawings = drawings;
        _knowledgeRunner = knowledgeRunner;
        _models = models;
        _proposals = proposals;
        _breakdowns = breakdowns;
        _conversationWarmer = conversationWarmer;
        // A conversation is read again once a turn the person started has ended and its review with it, since the turn
        // and what it remembered changed what the next request opens with.
        turns.Settled += (plugin, subject, conversationId) =>
            _ = conversationWarmer.WarmAsync(plugin, subject, conversationId, CancellationToken.None);
        _agents = agents;
        _subagents = subagents;
        _notices = notices;
        _personStore = personStore;
        _person = person;
        _personLimits = personLimits.Value;
        _registry = registry;
        _reading = reading;
        _warmer = warmer;
        _turns = turns;
        _attachments = attachments;
        _conversations = conversations;
        _images = images;
        _calibration = calibration;
        _compactor = compactor;
        _events = events;
        _memories = memories;
        _memoryLimits = memoryLimits.Value;
        _approvals = approvals;
        _options = options.Value;
        _thinkDefault = backend.Value.Think;
        _profiles = profile;
        _modelId = backend.Value.Model;
        _logger = logger;
        _signals = new HarnessSignals(turns, notices);
    }

    private readonly string _modelId;
    private readonly HarnessSignals _signals;
    private readonly HostCalls? _hostCalls;

    /// <summary>
    /// Raised, with the agent's id, when work may be waiting to start: a turn ended, or a wake was held in an inbox. What
    /// <see cref="WorkAsync"/> answers is then worth reading.
    /// </summary>
    public event Action<string>? WorkChanged
    {
        add => _turns.WorkChanged += value;
        remove => _turns.WorkChanged -= value;
    }

    // ---- profiles -----------------------------------------------------------------------------

    /// <summary>Registers <paramref name="plugin"/>'s profile, warming its prompt the first time; answers its hash.</summary>
    public async Task<Answer<string>> RegisterProfileAsync(string plugin, PluginProfile profile, CancellationToken cancellationToken)
    {
        Registration registration;
        try
        {
            registration = _registry.Register(plugin, profile);
        }
        catch (AssistantTextUnavailableException ex)
        {
            _logger.LogError(ex, "Registering the profile of {Plugin} failed: the base prompt is missing", plugin);
            return Answer<string>.Refused(HarnessErrors.PromptUnavailable, ex.Message);
        }

        if (registration.Problems.Count > 0)
            return Answer<string>.Refused(HarnessErrors.ProfileInvalid, problems: registration.Problems);

        if (registration.Added)
        {
            _logger.LogInformation("Registered the profile of {Plugin} as {Hash}", plugin, registration.Profile!.Hash);
            _warmer.Warm(registration.Profile);
            _knowledgeRunner.Wake();
        }

        return Answer<string>.Of(registration.Profile!.Hash);
    }

    // ---- turns --------------------------------------------------------------------------------

    /// <summary>
    /// Takes a message: answers the turn it started or its message id already started, or, when its conversation's inbox
    /// holds it, the turn that takes input there and what holds it.
    /// </summary>
    public async Task<Answer<TurnStart>> StartTurnAsync(string plugin, TurnRequest request, CancellationToken cancellationToken)
    {
        var admitted = await AdmitAsync(plugin, request, cancellationToken);
        return admitted.Refusal is { } refusal
            ? Answer<TurnStart>.Refused(refusal)
            : Answer<TurnStart>.Of(new TurnStart(admitted.Value!.Turn.Id, admitted.Value.Held));
    }

    /// <summary>
    /// Takes a message into its conversation's inbox, the one way into a conversation: on a conversation a turn takes input
    /// on it is held there (<see cref="Admittance.Held"/>) for that turn or the next; on any other it is delivered at once,
    /// and starts its turn.
    /// </summary>
    internal Task<Answer<Admittance>> AdmitAsync(
        string plugin, TurnRequest request, CancellationToken cancellationToken, ProvisionalGate? provisional = null) =>
        AdmitAsync(plugin, request, null, cancellationToken, provisional);

    // <paramref name="steered"/> is the person's message that has the turn of a queued input start and goes into it.
    private async Task<Answer<Admittance>> AdmitAsync(
        string plugin, TurnRequest request, TurnRequest? steered, CancellationToken cancellationToken, ProvisionalGate? provisional = null)
    {
        if (TurnProblems(request) is { Count: > 0 } problems)
            return Answer<Admittance>.Refused(HarnessErrors.BadRequest, problems: problems);

        // A message id already opened, or already answered by a turn it was steered into, is answered with that turn.
        if (_turns.FindByMessage(plugin, request.Person.Subject, request.MessageId) is { } opened)
            return Answer<Admittance>.Of(new Admittance(opened));

        // A turn that names no profile runs under the agent's current one, and one in a helper's conversation under the helper's.
        if ((string.IsNullOrWhiteSpace(request.ProfileHash)
                ? await _subagents.HelperProfileAsync(plugin, ConversationKeys.Of(request.Person.Subject, request.ConversationId), cancellationToken) ?? _registry.Current(plugin)
                : _registry.Find(plugin, request.ProfileHash))
            is not { } profile)
            return Answer<Admittance>.Refused(HarnessErrors.ProfileUnknown);

        var asked = request;
        // A queued input's turn is the input's message, as the inbox holds it, or the reports told together with it.
        InboxRow? queued = null;
        IReadOnlyList<InboxRow> taking = [];
        if (request.InputId is { } inputId)
        {
            if (_turns.QueuedInput(plugin, inputId) is not { } input)
                return Answer<Admittance>.Refused(HarnessErrors.InputUnknown);
            queued = input.Row;
            taking = _turns.TakenWith(queued);
            request = input.Request with
            {
                ProfileHash = request.ProfileHash,
                Delivery = null,
                InputId = null,
            };

            // What nobody started does not take the card back from whoever has it: it stays in the inbox.
            if (_turns.WaitsForModel(queued))
                return Answer<Admittance>.Refused(HarnessErrors.ModelAway);
            // A wake for followed work says how it stands as its turn starts, and is none when nothing is left to tell.
            if (queued.Source?.Kind == InputSources.Work)
            {
                if (_turns.Monitors is not { } monitors
                    || await monitors.TellAsync(plugin, queued.Subject, queued.ConversationId, queued.MessageId, cancellationToken) is not { } telling)
                {
                    _turns.Discard(plugin, queued);
                    return Answer<Admittance>.Refused(HarnessErrors.NothingToTell);
                }

                request = request with { Prompt = telling.Text };
                queued = queued with { Source = telling.Source };
            }
            else if (WaitingReports.Joins(queued))
            {
                var working = WaitingReports.IsSubagents(queued)
                    ? await _subagents.StillWorkingAsync(plugin, queued.ConversationKey, cancellationToken)
                    : [];
                request = request with { Prompt = WaitingReports.TextOf(taking, working) };
                queued = queued with { Source = WaitingReports.SourceOf(taking) };
            }

            // What comes by itself is said to somebody who talks with the assistant in that conversation.
            if (queued.Source is { Attended: not true } && Voice?.SpokenIn(plugin, queued.Subject, queued.ConversationId) is { } aloud)
                request = request with { Speak = true, SpeechFormat = aloud, Switches = (request.Switches ?? new TurnSwitches()) with { VoiceStyle = true } };

            // A message steered into the turn is answered there as in a turn of its own.
            if (steered is not null)
                request = request with
                {
                    Speak = steered.Speak,
                    SpeechFormat = steered.SpeechFormat,
                    Switches = steered.Switches,
                    MayDraw = steered.MayDraw,
                    MayManageKnowledge = steered.MayManageKnowledge,
                };
        }

        var started = await StartAsync(plugin, request, profile, queued is null, cancellationToken, queued?.Source, provisional, taking);
        // What it was to start on changed as it started: a wake gained an occurrence, or one of several commands' ends was cancelled.
        return started.Refusal is { Error: HarnessErrors.InputUnknown } && asked.InputId is { } still && _turns.QueuedInput(plugin, still) is not null
            ? await AdmitAsync(plugin, asked, steered, cancellationToken, provisional)
            : started;
    }

    private async Task<Answer<Admittance>> StartAsync(
        string plugin, TurnRequest request, RegisteredProfile profile, bool fromPerson, CancellationToken cancellationToken,
        InputSource? source = null, ProvisionalGate? provisional = null, IReadOnlyList<InboxRow>? taking = null)
    {
        var key = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        if (request.Resume)
        {
            var unfinished = await _conversations.GetUnfinishedAsync(plugin, key, cancellationToken);
            if (unfinished is null)
                return Answer<Admittance>.Refused(HarnessErrors.NothingToResume);

            // The turn's files were claimed when it began, and its prompt is the one it has.
            var resumed = _turns.Admit(plugin, request, profile, resumedPrompt: unfinished.Entry.Turn!.UserPrompt);
            return resumed.Busy ? Answer<Admittance>.Refused(HarnessErrors.TurnRunning) : Answer<Admittance>.Of(new Admittance(resumed.Turn!));
        }

        if (request.Continue)
        {
            // The turn it picks up is read as it stands, and the turn has no prompt of its own.
            if (await _conversations.GetContinuationAsync(plugin, key, cancellationToken) is null)
                return Answer<Admittance>.Refused(HarnessErrors.NothingToContinue);

            var continued = _turns.Admit(plugin, request, profile, resumedPrompt: "");
            return continued.Busy ? Answer<Admittance>.Refused(HarnessErrors.TurnRunning) : Answer<Admittance>.Of(new Admittance(continued.Turn!));
        }

        // A rewind is a turn of its own, never an input another turn takes. It goes back to a turn the conversation shows.
        var rewinding = request.RewindThrough is not null;
        if (request.RewindThrough is { } through && !await _conversations.CanRewindAsync(plugin, key, through, cancellationToken))
            return Answer<Admittance>.Refused(HarnessErrors.RewindUnknown, "rewindThrough names no turn the conversation holds.");

        // A turn takes input on the conversation: the message waits in its inbox, for that turn or the next. A queued
        // input's turn is the inbox delivering it, and is held no further.
        if (!rewinding && fromPerson && _turns.Hold(plugin, request, request.Attachments?.Count ?? 0) is { } hold)
            return HeldAnswer(request, hold);

        // A message to a conversation whose turn this harness left unfinished resumes it, the message steered in.
        if (!rewinding && fromPerson && request.Attachments is not { Count: > 0 } && request.Answers is not { Count: > 0 }
            && await _conversations.GetUnfinishedAsync(plugin, key, cancellationToken) is { } left
            && _turns.Hold(plugin, request, 0, steer: true) is { Row: not null } steered)
        {
            var resume = request with { Resume = true, Prompt = "", Delivery = null };
            var resumed = _turns.Admit(plugin, resume, profile, resumedPrompt: left.Entry.Turn!.UserPrompt);
            if (resumed.Turn is { } running)
                return Answer<Admittance>.Of(new Admittance(running));
            // A turn took the conversation meanwhile: the steer is its.
            return HeldAnswer(request, steered with { Taking = _turns.Hold(plugin, request, 0)?.Taking });
        }

        // Reports of the conversation's sub-agents wait for the others: the message ends the wait. Their turn starts now, and the
        // message waits behind it or goes into it, so what it asks is answered by one who has read them. Answers to a question
        // go first, since another turn between would let the question lapse.
        if (!rewinding && fromPerson && request.Answers is not { Count: > 0 } && _turns.ReportWaiting(plugin, key) is { } report)
        {
            await AdmitAsync(
                plugin,
                new TurnRequest
                {
                    MessageId = report.MessageId,
                    ProfileHash = request.ProfileHash,
                    ConversationId = request.ConversationId,
                    Person = request.Person,
                    InputId = report.Id,
                },
                request.Delivery == InputDeliveries.Steer ? request : null, cancellationToken);
            if (_turns.Hold(plugin, request, request.Attachments?.Count ?? 0) is { } behind)
                return HeldAnswer(request, behind);
        }

        var attached = await AttachmentAdmission.ClaimAsync(
            plugin, request, _attachments, _conversations, _images, _calibration, _options.Attachments, cancellationToken);
        if (attached.Refusal is { } refusal)
            return Answer<Admittance>.Refused(refusal);

        var admission = _turns.Admit(plugin, request, profile, attached.Value!, source: source, provisional: provisional, taking: taking);
        if (admission.QueueFull)
            return Answer<Admittance>.Refused(HarnessErrors.QueueFull);
        if (admission.Gone)
            return Answer<Admittance>.Refused(HarnessErrors.InputUnknown);

        // The turns ahead of a rewind's turn are stopped once it is admitted, so a request that is refused stops nothing.
        if (rewinding && admission.Created)
            _turns.StopAhead(admission.Turn!);
        return Answer<Admittance>.Of(new Admittance(admission.Turn!));
    }

    private static Answer<Admittance> HeldAnswer(TurnRequest request, HoldOutcome hold) =>
        hold.Full || hold.Row is null
            ? Answer<Admittance>.Refused(HarnessErrors.QueueFull)
            : Answer<Admittance>.Of(new Admittance(
                hold.Taking!,
                new HeldInput(hold.Row.Id, hold.Row.Delivery, hold.Taking?.Id ?? "")));

    internal HarnessTurn? Find(string plugin, string turnId) => _turns.Find(plugin, turnId);

    /// <summary>The plugin's turn, when it is the subject's own: another person's is as unknown as one that never was.</summary>
    internal HarnessTurn? FindOf(string plugin, string subject, string turnId) =>
        _turns.Find(plugin, turnId) is { } turn && string.Equals(turn.Request.Person.Subject, subject, StringComparison.Ordinal) ? turn : null;

    /// <summary>What happens to a person, as every surface of theirs is told it.</summary>
    internal EventLog<PersonEvent> EventsOf(string plugin, string subject) => _events.Follow(plugin, subject);

    /// <summary>A person's turns that have not ended.</summary>
    public RunningTurns RunningTurnsOf(string plugin, string subject) => new()
    {
        Turns =
        [
            .. _turns.OpenTurnsOf(plugin, subject).Select(t => new RunningTurn
            {
                TurnId = t.Id,
                ConversationId = t.Request.ConversationId,
                Prompt = AnswerText.Of(t.Request.Prompt, t.Request.Answers),
                StartedBy = t.Request.Person.DisplayName,
                StartedAt = t.StartedAt,
                State = t.Running ? TurnStates.Running : TurnStates.Queued,
                QueuedBehind = t.QueuedBehind,
                Unattended = t.Attended ? null : true,
                Source = t.Source,
            }),
        ],
    };

    /// <summary>What a person's turns ask of them and nobody has answered, oldest first.</summary>
    internal IReadOnlyList<PermissionAskedEvent> WaitingAsksOf(string plugin, string subject) =>
    [
        .. _turns.OpenTurnsOf(plugin, subject).SelectMany(t => t.WaitingAsks().Select(ask => new PermissionAskedEvent
        {
            ConversationId = t.Request.ConversationId, TurnId = t.Id, Request = ask,
        })),
    ];

    /// <summary>
    /// Gives an embedding app the monitors to drive: their changes reach it as <c>clock.changed</c>. The app runs their
    /// rounds and answers their polls itself (<see cref="MonitorBook"/>).
    /// </summary>
    public void Drive(Monitors.MonitorBook monitors) => _signals.Watch(monitors);

    /// <summary>The time on the harness's clock.</summary>
    public DateTimeOffset Now => _turns.Now;

    /// <summary>
    /// What <paramref name="plugin"/> is to pick up here: its turns running or waiting, and the conversations this harness
    /// left with an unfinished turn and nothing running on them, oldest first.
    /// </summary>
    public async Task<PluginWork> WorkAsync(string plugin, CancellationToken cancellationToken = default)
    {
        var running = _turns.OpenTurns(plugin);
        var unfinished = new List<UnfinishedWork>();
        var leftUnfinished = new HashSet<string>(StringComparer.Ordinal);
        foreach (var left in (await _conversations.ListUnfinishedAsync(plugin, cancellationToken)).OrderBy(u => u.StartedAt))
        {
            leftUnfinished.Add(left.ConversationId);
            if (_turns.Busy(plugin, left.ConversationId) || ConversationKeys.Split(left.ConversationId) is not { } split)
                continue;
            unfinished.Add(new UnfinishedWork
            {
                Subject = split.Subject,
                DisplayName = left.UserDisplay,
                ConversationId = split.ConversationId,
                MessageId = left.MessageId,
                StartedAt = left.StartedAt,
            });
        }

        var idle = (await _subagents.WaitsAsync(plugin, leftUnfinished, cancellationToken))
            .Where(w => !w.OthersWork).Select(w => w.Wait.ConversationKey).ToHashSet(StringComparer.Ordinal);
        var queued = new List<QueuedWork>();
        foreach (var rows in _turns.Due(plugin, leftUnfinished, idle))
        {
            var first = rows[0];
            queued.Add(new QueuedWork
            {
                InputId = first.Id,
                Subject = first.Subject,
                DisplayName = first.DisplayName,
                ConversationId = first.ConversationId,
                MessageId = first.MessageId,
                ProfileHash = first.ProfileHash,
                Source = WaitingReports.Joins(first) ? WaitingReports.SourceOf(rows) : first.Source,
            });
        }

        return new PluginWork
        {
            Running =
            [
                .. running.Select(t => new WorkTurn
                {
                    TurnId = t.Id,
                    Subject = t.Request.Person.Subject,
                    DisplayName = t.Request.Person.DisplayName,
                    ConversationId = t.Request.ConversationId,
                    ProfileHash = t.Request.ProfileHash,
                }),
            ],
            Unfinished = unfinished,
            // A conversation with an unfinished turn resumes it first; what is queued on it is due after.
            Queued = queued,
        };
    }

    /// <summary>
    /// When queued work falls due by time alone, the agent <paramref name="plugin"/>'s or, for null, any agent's: the end of the
    /// nearest wait of sub-agents' reports for the others. Null when nothing waits for a time. Whoever starts the work reads
    /// <see cref="WorkAsync"/> again then.
    /// </summary>
    public async Task<DateTimeOffset?> NextWorkAsync(string? plugin = null, CancellationToken cancellationToken = default)
    {
        var now = _turns.Now;
        DateTimeOffset? next = null;
        foreach (var (wait, othersWork) in await _subagents.WaitsAsync(plugin, null, cancellationToken))
            if (othersWork && wait.Until > now && (next is null || wait.Until < next))
                next = wait.Until;
        return next;
    }

    /// <summary>What a person's conversation's inbox holds, oldest first.</summary>
    public ConversationInbox InboxOf(string plugin, string subject, string conversationId) =>
        new() { Inputs = _turns.InboxOf(plugin, subject, conversationId) };

    /// <summary>Changes an input between steer and queue; false when the inbox no longer holds it.</summary>
    public bool ChangeInput(string plugin, string subject, string conversationId, string inputId, string delivery) =>
        _turns.ChangeInput(plugin, subject, conversationId, inputId, delivery);

    /// <summary>Cancels an input; false when the inbox no longer held it.</summary>
    public bool CancelInput(string plugin, string subject, string conversationId, string inputId) =>
        _turns.CancelInput(plugin, subject, conversationId, inputId);

    /// <summary>Cancels a turn; false when it is not <paramref name="plugin"/>'s.</summary>
    public bool Cancel(string plugin, string turnId) => _turns.Cancel(plugin, turnId);

    // ---- tool calls ---------------------------------------------------------------------------

    /// <summary>Answers a call the turn is waiting on.</summary>
    public HarnessError? AnswerTool(string plugin, string turnId, string callId, ToolResultPost post)
    {
        if (_turns.Find(plugin, turnId) is not { } turn)
            return Error(HarnessErrors.TurnUnknown);
        if (ResultProblems(turn, callId, post) is { Count: > 0 } problems)
            return Error(HarnessErrors.BadRequest, problems: problems);
        return OutcomeOf(turn.Answer(callId, post));
    }

    /// <summary>Reports a running call's progress, which also keeps its timeout from running out.</summary>
    public HarnessError? ReportProgress(string plugin, string turnId, string callId, string text) =>
        _turns.Find(plugin, turnId) is { } turn ? OutcomeOf(turn.Progress(callId, text)) : Error(HarnessErrors.TurnUnknown);

    /// <summary>A running call asks before it acts: the rules decide, or the person is asked.</summary>
    public async Task<Answer<PermissionDecision>> AskAsync(
        string plugin, string turnId, string callId, PermissionAskPost post, CancellationToken cancellationToken)
    {
        if (_turns.Find(plugin, turnId) is not { } turn)
            return Answer<PermissionDecision>.Refused(HarnessErrors.TurnUnknown);
        if (AskProblems(post) is { Count: > 0 } problems)
            return Answer<PermissionDecision>.Refused(HarnessErrors.BadRequest, problems: problems);

        var (outcome, decision) = await _turns.AskAsync(turn, callId, post, cancellationToken);
        return outcome switch
        {
            CallOutcome.Accepted => Answer<PermissionDecision>.Of(decision!),
            CallOutcome.Closed => Answer<PermissionDecision>.Refused(HarnessErrors.CallClosed),
            _ => Answer<PermissionDecision>.Refused(HarnessErrors.CallUnknown),
        };
    }

    /// <summary>The person's answer to an ask of one of their turns.</summary>
    public async Task<HarnessError?> ReplyAsync(
        string plugin, string subject, string turnId, string requestId, PermissionReplyPost post, CancellationToken cancellationToken)
    {
        if (!PermissionReplies.All.Contains(post.Reply))
            return Error(HarnessErrors.BadRequest, $"reply is one of {string.Join(", ", PermissionReplies.All)}.");
        if (post.Message is { Length: > MaxReplyMessage })
            return Error(HarnessErrors.BadRequest, $"message is at most {MaxReplyMessage} characters.");
        if (post.Source is { Length: > AnswerSources.MaxLength })
            return Error(HarnessErrors.BadRequest, $"source is at most {AnswerSources.MaxLength} characters.");
        post = post with { Source = string.IsNullOrWhiteSpace(post.Source) ? null : post.Source.Trim() };

        return await _turns.ReplyAsync(plugin, subject, turnId, requestId, post, cancellationToken) switch
        {
            ReplyOutcome.Accepted => null,
            ReplyOutcome.Replied => Error(HarnessErrors.PermissionReplied),
            _ => Error(HarnessErrors.PermissionUnknown),
        };
    }

    // ---- conversations ------------------------------------------------------------------------

    /// <summary>Completes when no memory review is running or due to start.</summary>
    public Task ReviewsIdleAsync() => _turns.ReviewsIdleAsync();

    /// <summary>
    /// Completes when no turn is running or waiting, and the work each one's end does (its report, its memory review, its
    /// settle) is over.
    /// </summary>
    public Task TurnsIdleAsync() => _turns.TurnsIdleAsync();

    /// <summary>
    /// Lists a person's conversations under the plugin. A hidden conversation is left out unless
    /// <paramref name="includeHidden"/> is set, and then it is listed with <see cref="ConversationInfo.Hidden"/> set.
    /// </summary>
    public async Task<Answer<ConversationList>> ListConversationsAsync(
        string plugin, string subject, bool includeHidden, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConversationList>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var rows = await _conversations.ListConversationsAsync(
            plugin, ConversationKeys.ScopeOf(subject), includeDeleted: includeHidden, cancellationToken);
        var children = (await _subagents.OfPersonAsync(plugin, subject, cancellationToken)).ToList();
        return Answer<ConversationList>.Of(new ConversationList
        {
            Conversations =
            [
                .. rows.Select(r =>
                {
                    var info = ConversationShapes.InfoOf(r, subject, _thinkDefault);
                    if (children.FirstOrDefault(c => c.Id == info.Id) is { } child)
                    {
                        info.Subagent = child;
                        if (!r.Named)
                            info.Title = child.Description;
                    }

                    var mine = children.Where(c => c.ParentId == info.Id).ToList();
                    info.SubagentsWorking = mine.Count(c => c.State is SubagentStates.Working or SubagentStates.Waiting);
                    info.SubagentAsking = mine.Any(c => c.State == SubagentStates.Waiting);
                    return info;
                }),
            ],
        });
    }

    /// <summary>
    /// Brings a conversation into being, by the id the caller gives or a new one. One that is there already is answered as it is.
    /// </summary>
    public async Task<Answer<ConversationStart>> StartConversationAsync(
        string plugin, string subject, string? id, CancellationToken cancellationToken)
    {
        id = id?.Trim();
        if (string.IsNullOrEmpty(id))
            id = Guid.NewGuid().ToString("N");
        if (id.Length > 200 || id.Contains('/'))
            return Answer<ConversationStart>.Refused(HarnessErrors.BadRequest, "conversationId is at most 200 characters and holds no '/'.");

        var key = ConversationKeys.Of(subject, id);
        var created = await _conversations.CreateConversationAsync(plugin, key, cancellationToken);
        if (created)
            _events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = id });

        var row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken))
            .FirstOrDefault(r => r.ConversationId == key);
        return Answer<ConversationStart>.Of(new ConversationStart(
            row is null
                ? new ConversationInfo { Id = id, Title = ConversationTitle.NewConversation, Think = _thinkDefault }
                : ConversationShapes.InfoOf(row, subject, _thinkDefault),
            created));
    }

    /// <summary>
    /// Reads one of a person's conversations as its history: every turn, compaction checkpoint, notice and memory review, oldest first,
    /// with its branch origin and its branches. An id with no history reads as an empty one. <paramref name="now"/>
    /// is the time the entries' ages are stated from.
    /// </summary>
    public async Task<Answer<ConversationHistory>> ReadConversationAsync(
        string plugin, string subject, string id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConversationHistory>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var key = ConversationKeys.Of(subject, id);
        var entries = await _conversations.GetHistoryAsync(plugin, key, cancellationToken);
        var preferences = await _conversations.GetPreferencesAsync(plugin, key, cancellationToken);
        var origin = await _conversations.GetBranchSourceAsync(plugin, key, cancellationToken);
        var branches = await _conversations.ListBranchesAsync(plugin, key, cancellationToken);

        // A review that wrote nothing is recorded for its count and told to nobody.
        var reviews = (await _conversations.ListMemoryReviewsAsync(plugin, key, cancellationToken))
            .Where(r => r.Remembered.Count + r.Forgotten.Count > 0);
        // The person reading the conversation is the person opening it: what the harness owed them there they have seen.
        _notices.Opened(plugin, subject, id);
        var rules = await _conversations.ListRuleChangesAsync(plugin, key, cancellationToken);
        var told = entries.Select(e => ConversationShapes.EntryOf(e, now, subject, past => _pastIndex?.Shown(plugin, subject, past) ?? []))
            .Concat(rules.Select(r => new HistoryEntry
            {
                Kind = HistoryEntryKinds.Rule,
                CreatedAt = r.At,
                Rule = new HistoryRule { Permission = r.Permission, Title = r.Title, Allowed = r.Allowed },
            }))
            .Concat(reviews.Select(r => new HistoryEntry
            {
                Kind = HistoryEntryKinds.Review,
                CreatedAt = r.At,
                Review = new HistoryReview
                {
                    Remembered = [.. r.Remembered.Select(ConversationShapes.LineOf)],
                    Forgotten = [.. r.Forgotten.Select(ConversationShapes.LineOf)],
                },
            }))
            .OrderBy(e => e.CreatedAt);

        var child = await _subagents.OfChildAsync(plugin, subject, id, cancellationToken);
        if (child is not null)
            child = child with
            {
                ParentTitle = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken))
                    .FirstOrDefault(r => ConversationKeys.IdOf(subject, r.ConversationId) == child.ParentId)?.Title,
            };

        return Answer<ConversationHistory>.Of(new ConversationHistory
        {
            Id = id,
            Subagent = child,
            Subagents = await _subagents.InfosAsync(plugin, key, cancellationToken),
            Entries = [.. told],
            Think = preferences.Think ?? _thinkDefault,
            BranchedFrom = origin is null ? null : ConversationShapes.OriginOf(origin, subject),
            Branches =
            [
                .. branches.Select(b => new BranchLink
                {
                    ConversationId = ConversationKeys.IdOf(subject, b.ConversationId),
                    Title = b.Title,
                    ThroughRecordId = b.ThroughRecordId,
                }),
            ],
        });
    }

    /// <summary>
    /// How the conversation's next turn is answered. An id with no history answers what a conversation begins with. Reading it
    /// is not opening the conversation: what the person is owed there stays owed.
    /// </summary>
    public async Task<ConversationSettings> ReadSettingsAsync(string plugin, string subject, string id, CancellationToken cancellationToken)
    {
        var preferences = await _conversations.GetPreferencesAsync(plugin, ConversationKeys.Of(subject, id), cancellationToken);
        return new ConversationSettings
        {
            Think = preferences.Think ?? _thinkDefault,
            Model = Named(await _turns.ModelAsync(plugin, subject, id, cancellationToken)),
            Models = [.. _profiles.Models.Select(Named)],
            Mode = (await _turns.ModeAsync(plugin, subject, id, cancellationToken))?.Id,
            Modes = [.. _registry.Modes(plugin).Select(m => new ConversationModeChoice(m.Id, m.Name))],
        };
    }

    /// <summary>
    /// Sets the mode a conversation is in, from the next thing the assistant does, and tells the person's surfaces. What waits for
    /// the person's word and the mode allows goes on; what it would refuse stays theirs to answer. Set in a sub-agent's conversation
    /// it is its parent's. A mode the agent does not offer is <c>400 bad-request</c>.
    /// </summary>
    public async Task<Answer<ConversationSettings>> SetModeAsync(
        string plugin, string subject, string conversationId, string mode, CancellationToken cancellationToken)
    {
        if (_registry.Modes(plugin).All(m => m.Id != mode))
            return Answer<ConversationSettings>.Refused(HarnessErrors.BadRequest, $"This conversation has no mode {mode}.");

        var holder = await _turns.ModeHolderAsync(plugin, subject, conversationId, cancellationToken);
        await _conversations.SetPreferencesAsync(plugin, ConversationKeys.Of(subject, holder), new Llm.Models.ConversationPreferences(null, mode), cancellationToken);
        foreach (var id in new[] { holder, conversationId }.Distinct(StringComparer.Ordinal))
        {
            var now = await ReadSettingsAsync(plugin, subject, id, cancellationToken);
            _events.Publish(plugin, subject, new SwitchesChanged(id, now.Think, now.Mode, now.Model.Id));
        }

        await _turns.SettleAllowedAsync(plugin, subject, cancellationToken);
        return Answer<ConversationSettings>.Of(await ReadSettingsAsync(plugin, subject, conversationId, cancellationToken));
    }

    private ConversationModel Named(ServedModel model) => new() { Id = model.Id ?? _modelId, Name = model.Name };

    /// <summary>
    /// Sets the model a conversation is answered by, from its next turn, and tells the person's surfaces. Set in a sub-agent's
    /// conversation it is its parent's. A model that is none of the harness's is <c>400 bad-request</c>.
    /// </summary>
    public async Task<Answer<ConversationSettings>> SetModelAsync(
        string plugin, string subject, string conversationId, string model, CancellationToken cancellationToken)
    {
        if (_profiles.Models.All(m => m.Id != model))
            return Answer<ConversationSettings>.Refused(HarnessErrors.BadRequest, $"There is no model {model}.");

        var holder = await _turns.ModeHolderAsync(plugin, subject, conversationId, cancellationToken);
        await _conversations.SetPreferencesAsync(plugin, ConversationKeys.Of(subject, holder), new Llm.Models.ConversationPreferences(null, Model: model), cancellationToken);
        foreach (var id in new[] { holder, conversationId }.Distinct(StringComparer.Ordinal))
        {
            var now = await ReadSettingsAsync(plugin, subject, id, cancellationToken);
            _events.Publish(plugin, subject, new SwitchesChanged(id, now.Think, now.Mode, now.Model.Id));
        }

        return Answer<ConversationSettings>.Of(await ReadSettingsAsync(plugin, subject, conversationId, cancellationToken));
    }

    /// <summary>
    /// What is in the conversation's context window now, itemized (<see cref="ContextBreakdown"/>): the request of the turn that
    /// is running, or the one the conversation's next turn would open with. An id with no history answers for the system
    /// prompt, the tools, the skills and the person's memory.
    /// </summary>
    public Task<Answer<ContextBreakdown>> ReadContextAsync(
        string plugin, string subject, string id, CancellationToken cancellationToken) =>
        _breakdowns.ReadAsync(plugin, subject, id, cancellationToken);

    /// <summary>Reads the conversation's next request ahead of the person's message (<see cref="ConversationWarmer"/>).</summary>
    public Task<Answer<ConversationWarming>> WarmConversationAsync(
        string plugin, string subject, string id, CancellationToken cancellationToken) =>
        _conversationWarmer.WarmAsync(plugin, subject, id, cancellationToken);

    /// <summary>
    /// Tells the conversations whose background commands an earlier harness's end cut off. A host calls it once, as it starts.
    /// </summary>
    public void RecoverCommands() => _shell?.Recover();

    // The longest what a person had going is waited for before it is erased.
    private static readonly TimeSpan StopsWithin = TimeSpan.FromSeconds(30);

    // Whether a subject names a person. The agents' drafts of knowledge stand in the memory store under an owner of their own, whom no
    // call that is a person's reaches.
    private static bool IsPerson(string subject) => !string.IsNullOrWhiteSpace(subject) && !Llm.Models.MemoryOwners.IsKnowledge(subject);

    /// <summary>What is kept of a person under the agent, or null for a host that keeps no count.</summary>
    public async Task<Answer<PersonHoldings>> HoldingsAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject) || _holdings is not { } holdings)
            return Answer<PersonHoldings>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var listed = await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken);
        return Answer<PersonHoldings>.Of(holdings.Of(plugin, subject, listed.Count) with { LimitBytes = _holdingRules.LimitOf(plugin) });
    }

    /// <summary>
    /// Erases everything the harness keeps of a person under the agent: what they have going is stopped first, so nothing is
    /// written after. Answers what is still there. What they set about themselves stays, which every agent reads.
    /// </summary>
    public async Task<Answer<PersonHoldings>> EraseHoldingsAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject) || _holdings is not { } holdings)
            return Answer<PersonHoldings>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");

        var going = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), includeDeleted: true, cancellationToken: cancellationToken))
            .Select(c => ConversationKeys.IdOf(subject, c.ConversationId)).ToList();
        await StopAsync(plugin, subject, _ => true, going);
        await _turns.ForgetAsync(plugin, [.. going.Select(id => ConversationKeys.Of(subject, id))], cancellationToken);
        holdings.ErasePerson(plugin, subject);
        foreach (var id in going)
            _events.Publish(plugin, subject, new ConversationDeletedEvent { ConversationId = id });
        _logger.LogInformation("Everything kept of a person under {Plugin} was erased", plugin);
        return await HoldingsAsync(plugin, subject, cancellationToken);
    }

    // Stops what runs in the person's conversations. It is not the request's to cut short: half of it stopped is worse than a wait.
    private async Task StopAsync(string plugin, string subject, Func<string, bool> which, IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
            _shell?.Erase(plugin, subject, id);
        _drawings?.CancelAll(plugin, subject, which);
        await StopTurnsAsync(plugin, subject, which);
    }

    // Ends the turns, the messages and wakes that wait for one, and the monitors that would wake the conversations again.
    private async Task StopTurnsAsync(string plugin, string subject, Func<string, bool> which)
    {
        using var within = new CancellationTokenSource(StopsWithin);
        await _turns.StopConversationsAsync(plugin, subject, which, within.Token);
        if (_turns.Monitors is { } monitors)
            await monitors.EndAsync(plugin, subject, which, within.Token);
    }

    /// <summary>
    /// Deletes a person's conversation. For an agent whose host erases what is deleted, it is gone with its files, its
    /// sub-agents and its monitors (<see cref="Holdings.HoldingsList"/>). For any other a <c>deleted</c> entry takes it out of
    /// the person's list while every entry stays. Either way what it has going ends first, or its next wake would bring it back.
    /// Deleting what is deleted, or what never existed, is the state asked for.
    /// </summary>
    public async Task<HarnessError?> DeleteConversationAsync(string plugin, string subject, string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");
        if (_holdings is { } holdings && _holdingRules.Erases(plugin))
        {
            string[] ids = [id, .. holdings.ChildrenOf(plugin, subject, id)];
            await StopAsync(plugin, subject, ids.Contains, ids);
            // A turn that was stopped may have made one more.
            ids = [id, .. holdings.ChildrenOf(plugin, subject, id)];
            await _turns.ForgetAsync(plugin, [.. ids.Select(one => ConversationKeys.Of(subject, one))], cancellationToken);
            holdings.EraseConversations(plugin, subject, ids);
            foreach (var gone in ids)
                _events.Publish(plugin, subject, new ConversationDeletedEvent { ConversationId = gone });
            return null;
        }

        string[] its = [id, .. _holdings?.ChildrenOf(plugin, subject, id) ?? []];
        foreach (var one in its)
            _shell?.StopAll(plugin, subject, one);
        await StopTurnsAsync(plugin, subject, its.Contains);
        await _turns.ForgetAsync(plugin, [.. its.Select(one => ConversationKeys.Of(subject, one))], cancellationToken);
        await _conversations.SoftDeleteAsync(plugin, ConversationKeys.Of(subject, id), cancellationToken);
        _events.Publish(plugin, subject, new ConversationDeletedEvent { ConversationId = id });
        return null;
    }

    /// <summary>Folds a person's conversation's earlier turns into a summary on its profile's slot.</summary>
    public async Task<Answer<CompactionResult>> CompactAsync(
        string plugin, string subject, string conversationId, string profileHash, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<CompactionResult>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        // A compaction that names no profile runs under the agent's current one, as a turn does.
        if ((string.IsNullOrWhiteSpace(profileHash) ? _registry.Current(plugin) : _registry.Find(plugin, profileHash)) is not { } profile)
            return Answer<CompactionResult>.Refused(HarnessErrors.ProfileUnknown);

        var result = await _compactor.CompactAsync(plugin, ConversationKeys.Of(subject, conversationId), profile.Family, cancellationToken);
        if (result.IsFailure)
            return Answer<CompactionResult>.Refused(HarnessErrors.BackendUnavailable, result.Error);

        if (result.Value!.Compacted)
            _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = conversationId, Change = ConversationChanges.Compacted });

        return Answer<CompactionResult>.Of(ConversationShapes.ResultOf(result.Value!));
    }

    /// <summary>
    /// Starts a conversation from conversation <paramref name="id"/> that keeps its turns through
    /// <see cref="BranchConversationRequest.ThroughRecordId"/>, under the id the request names or one minted;
    /// the original is untouched. A request for a branch that already exists, cut at the same turn, answers it
    /// unchanged, with <see cref="Branched.Created"/> false.
    /// </summary>
    public async Task<Answer<Branched>> BranchConversationAsync(
        string plugin, string subject, string id, BranchConversationRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<Branched>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var branchId = request.ConversationId?.Trim();
        if (string.IsNullOrEmpty(branchId))
            branchId = Guid.NewGuid().ToString("N");
        if (branchId.Length > 200 || branchId.Contains('/'))
            return Answer<Branched>.Refused(HarnessErrors.BadRequest, "conversationId is at most 200 characters and holds no '/'.");

        var branchKey = ConversationKeys.Of(subject, branchId);
        var outcome = await _conversations.CreateBranchAsync(
            plugin, ConversationKeys.Of(subject, id), branchKey, request.ThroughRecordId, cancellationToken);
        switch (outcome)
        {
            case BranchOutcome.UnknownConversation:
                return Answer<Branched>.Refused(HarnessErrors.NotFound, "There is no such conversation.");
            case BranchOutcome.NotATurn:
                return Answer<Branched>.Refused(HarnessErrors.BadRequest, "throughRecordId is not a turn the conversation holds.");
            case BranchOutcome.Conflict:
                return Answer<Branched>.Refused(HarnessErrors.BadRequest, "conversationId already names a conversation that is not this branch.");
        }

        var origin = await _conversations.GetBranchSourceAsync(plugin, branchKey, cancellationToken);
        var from = origin is null ? null : ConversationShapes.OriginOf(origin, subject);
        var created = outcome == BranchOutcome.Created;
        if (created)
            _events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = branchId, BranchedFrom = from });

        var row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken))
            .FirstOrDefault(r => r.ConversationId == branchKey);
        var info = row is null
            ? new ConversationInfo { Id = branchId, Title = ConversationTitle.NewConversation, Think = _thinkDefault, BranchedFrom = from }
            : ConversationShapes.InfoOf(row, subject, _thinkDefault);
        return Answer<Branched>.Of(new Branched(info, created));
    }

    /// <summary>
    /// Records the person's verdict on the turn <paramref name="recordId"/> of conversation <paramref name="id"/>:
    /// <c>up</c>, <c>down</c> with an optional note on what went wrong, or no rating to withdraw one. The turn
    /// must be the conversation's, its own or one a branch inherits.
    /// </summary>
    public async Task<HarnessError?> RateTurnAsync(
        string plugin, string subject, string id, long recordId, FeedbackRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");

        // No rating withdraws a verdict already left; anything else must name one of the two.
        TurnFeedbackRating? rating;
        switch (request.Rating?.Trim().ToLowerInvariant())
        {
            case "up": rating = TurnFeedbackRating.Up; break;
            case "down": rating = TurnFeedbackRating.Down; break;
            case null or "": rating = null; break;
            default: return Error(HarnessErrors.BadRequest, "rating must be 'up', 'down' or absent.");
        }
        if (request.Note is { Length: > MaxFeedbackNote })
            return Error(HarnessErrors.BadRequest, $"note is at most {MaxFeedbackNote} characters.");

        // A note explains a thumbs-down. Kept on a thumbs-up it would record a complaint against an answer
        // the person said was fine.
        var note = rating == TurnFeedbackRating.Down ? request.Note : null;
        if (!await _conversations.SetTurnFeedbackAsync(plugin, ConversationKeys.Of(subject, id), recordId, rating, note, cancellationToken))
            return Error(HarnessErrors.NotFound, "There is no such turn in the conversation.");

        _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = id, Change = ConversationChanges.Feedback });
        return null;
    }

    // ---- changes ------------------------------------------------------------------------------

    /// <summary>
    /// The person's decision on a change of their conversation. Keeping it records that. Undoing it runs the change's undo
    /// call, which the harness kept with the conversation, on the agent's server as the person who decides, and records
    /// what came of it.
    /// </summary>
    public async Task<Answer<ConfirmationResolution>> DecideChangeAsync(
        string plugin, string subject, string conversationId, string handle, string decision, CancellationToken cancellationToken,
        string? timeZone = null)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConfirmationResolution>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        if (!ConfirmationDecisions.All.Contains(decision))
            return Answer<ConfirmationResolution>.Refused(
                HarnessErrors.BadRequest, $"decision is one of {string.Join(", ", ConfirmationDecisions.All)}.");

        var key = ConversationKeys.Of(subject, conversationId);
        var held = (await _conversations.GetHistoryAsync(plugin, key, cancellationToken))
            .Where(e => e.Turn is not null)
            .SelectMany(e => e.Turn!.Tools)
            .Select(t => t.Pending)
            .FirstOrDefault(p => p is { IsChange: true } && p.Handle == handle);
        if (held is null)
        {
            // A change another person made stays standing and is told apart from one nobody holds.
            return await _conversations.FindChangeConversationAsync(plugin, handle, cancellationToken) is { } owner
                && ConversationKeys.Split(owner) is { } scoped && scoped.Subject != subject
                    ? Answer<ConfirmationResolution>.Refused(HarnessErrors.ConfirmationForeign, "That change is somebody else's.")
                    : Answer<ConfirmationResolution>.Refused(HarnessErrors.ConfirmationUnknown, "The conversation holds no change by that handle.");
        }

        if (held.Resolution is not null)
            return Answer<ConfirmationResolution>.Refused(HarnessErrors.ConfirmationHandled, "The change was already decided.");

        string status;
        string? result = null;
        if (decision == ConfirmationDecisions.Keep)
        {
            status = ConfirmationStatuses.Kept;
        }
        else if (_agents is null || !_agents.Serves(plugin) || held.Payload is not { } undo)
        {
            return Answer<ConfirmationResolution>.Refused(
                HarnessErrors.BadRequest, "This change can no longer be taken back: what made it is not here.");
        }
        else
        {
            _events.Publish(plugin, subject, new ConfirmationRunningEvent { ConversationId = conversationId, Handle = handle });
            var zone = timeZone is { Length: > 0 } && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _) ? timeZone : "UTC";
            var undone = await _agents.UndoAsync(
                plugin, subject, conversationId, undo, zone, new UndoSession(this, plugin, subject, conversationId), cancellationToken);
            status = undone.IsError || undone.Suspended ? ConfirmationStatuses.Failed : ConfirmationStatuses.Undone;
            result = undone.Text;
        }

        return Answer<ConfirmationResolution>.Of(await RecordChangeAsync(plugin, subject, conversationId, handle, status, result, cancellationToken));
    }

    // What an undo can ask: it runs outside any turn, so there is nobody to put an ask to. The person's saved approvals and
    // the conversation's own rules answer it, and an ask they do not allow is rejected.
    private sealed class UndoSession(LocalHarness harness, string plugin, string subject, string conversationId) : IAgentCallSession
    {
        public void Progress(string text)
        {
        }

        public async Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken)
        {
            var permission = string.IsNullOrWhiteSpace(ask.Permission) ? "" : ask.Permission.Trim();
            if (permission.Length == 0)
                return PermissionReplies.Reject;

            var approvals = await harness._turns.ApprovalsAsync(plugin, subject, cancellationToken);
            var here = await harness._turns.HereAsync(plugin, subject, conversationId, cancellationToken);
            var verdict = PermissionRules.Evaluate(
                permission, [.. ask.Patterns.Where(p => !string.IsNullOrEmpty(p))],
                harness._registry.Current(plugin)?.Profile.Permissions, approvals, here);
            return verdict.Effect == PermissionActions.Allow ? PermissionReplies.Once : PermissionReplies.Reject;
        }
    }

    /// <summary>Records how a change ended and tells the person's surfaces.</summary>
    internal async Task<ConfirmationResolution> RecordChangeAsync(
        string plugin, string subject, string conversationId, string handle, string status, string? result,
        CancellationToken cancellationToken)
    {
        await _conversations.RecordConfirmationAsync(plugin, ConversationKeys.Of(subject, conversationId), handle, status, result, cancellationToken);
        var resolution = new ConfirmationResolution { Status = status, Result = result, At = _turns.Now };
        _events.Publish(plugin, subject, new ConfirmationResolvedEvent { ConversationId = conversationId, Handle = handle, Resolution = resolution });
        return resolution;
    }

    // ---- attachments --------------------------------------------------------------------------

    // Why the person's files may take no more, or null when these fit.
    private HarnessError? Full(string plugin, string subject, long more) =>
        more > 0 && _holdings is { } holdings && _holdingRules.LimitOf(plugin) is { } limit && holdings.Of(plugin, subject, 0).Bytes + more > limit
            ? Error(HarnessErrors.StorageFull, $"Your files here take {limit / 1_000_000} MB, the most they may. Delete a chat or something remembered with a file first.")
            : null;

    /// <summary>
    /// A file of a conversation: only one that a turn of it named, or of a conversation it is made from. Null when there is none.
    /// </summary>
    internal async Task<Llm.Models.StoredAttachment?> HeldAttachmentAsync(
        string plugin, string subject, string conversationId, string attachmentId, CancellationToken cancellationToken)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        return await _attachments.GetAsync(plugin, attachmentId, cancellationToken) is { ConversationId: { } home } stored
            && stored.Owner == ConversationKeys.ScopeOf(subject)
            && (home == key || (await _conversations.ListAncestorsAsync(plugin, key, cancellationToken)).Contains(home))
                ? stored
                : null;
    }

    /// <summary>The pictures drawn in a conversation that are still there.</summary>
    internal Task<ImageList> PicturesAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        _drawings?.ListAsync(plugin, subject, conversationId, cancellationToken) ?? Task.FromResult(new ImageList());

    /// <summary>One of them; null when it is gone.</summary>
    internal Task<Llm.Models.StoredImage?> PictureAsync(
        string plugin, string subject, string conversationId, string imageId, CancellationToken cancellationToken) =>
        _drawings?.HeldAsync(plugin, subject, conversationId, imageId, cancellationToken) ?? Task.FromResult<Llm.Models.StoredImage?>(null);

    /// <summary>Takes a file a person attaches, for a turn of theirs to name; answers what it was taken as.</summary>
    public async Task<Answer<AttachmentInfo>> UploadAttachmentAsync(
        string plugin, string subject, string? name, byte[] bytes, CancellationToken cancellationToken)
    {
        var limits = _options.Attachments;
        var (taken, refusal) = AttachmentIntake.Take(bytes, name, limits, chars => _calibration.Tokens(null, chars));
        if (taken is null)
            return Answer<AttachmentInfo>.Refused(HarnessErrors.AttachmentRefused, refusal);
        // A picture is taken whatever the model reads: a turn that names one is refused when it reads none
        // (AttachmentAdmission), and a memory keeps one for the person and for a model that will.

        // An upload no turn named is kept only for a while; sweeping when another arrives keeps it so.
        await _attachments.RemoveUnusedAsync(_turns.Now - limits.UnusedRetention, cancellationToken);
        var attachment = new TurnAttachment
        {
            Id = "a_" + Guid.NewGuid().ToString("N"),
            Kind = taken.Kind,
            Name = taken.Name,
            MimeType = taken.MimeType,
            Size = taken.Bytes.Length,
        };
        if (Full(plugin, subject, taken.Bytes.Length) is { } full)
            return Answer<AttachmentInfo>.Refused(full.Error, full.Message);
        await _attachments.SaveAsync(plugin, ConversationKeys.ScopeOf(subject), attachment, taken.Bytes, cancellationToken);
        return Answer<AttachmentInfo>.Of(ConversationShapes.AttachmentInfoOf(attachment));
    }

    // ---- memory -------------------------------------------------------------------------------

    /// <summary>What the person's memory holds for <paramref name="plugin"/>: the lines that agent wrote.</summary>
    public async Task<Answer<MemoryList>> ListMemoriesAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject))
            return Answer<MemoryList>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var standing = await _memories.ListAsync(subject, plugin, cancellationToken);
        var (today, mayHold) = (DateOnly.FromDateTime(_turns.Now.UtcDateTime), PastMayHold(plugin, subject));
        return Answer<MemoryList>.Of(new MemoryList { Memories = [.. standing.Select(m => MemoryEntryOf(subject, m, today, mayHold))] });
    }

    /// <summary>
    /// Writes a memory the person entered or corrected under <paramref name="key"/>, which a listing's key
    /// rewrites rather than duplicates. Once a person has written a memory it is theirs. An agent whose definition turns the
    /// memory off takes no new entry; what it holds stays the person's to read and remove.
    /// </summary>
    public async Task<Answer<MemoryEntry>> WriteMemoryAsync(
        string plugin, string subject, string key, MemoryWrite write, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject))
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        if (_registry.Current(plugin)?.Profile.Memory == false)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.MemoryOff, $"The definition of {plugin} turns the person's memory off (memory: false); nothing new is saved.");
        if (MemoryKey.Sanitize(key) is not { } sanitized)
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "A memory needs a name made of letters and numbers.");

        var summary = write.Summary?.Trim();
        if (string.IsNullOrWhiteSpace(summary))
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest, "A memory needs a summary: the one line the assistant reads back. State the fact itself, not that a note exists.");
        if (summary.Length > _memoryLimits.MaxSummaryLength)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest,
                $"That summary is {summary.Length} characters and the limit is {_memoryLimits.MaxSummaryLength}. "
                + "Shorten it to the fact itself and put the detail in the body.");
        DateOnly? until = null;
        if (!string.IsNullOrWhiteSpace(write.Until))
        {
            if (!DateOnly.TryParseExact(write.Until.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "until is a day written yyyy-MM-dd.");
            until = day;
        }

        var current = await _memories.GetAsync(subject, plugin, sanitized, cancellationToken);
        if (write.Private == true)
            return await WritePrivateAsync(plugin, subject, sanitized, summary, until, write, current, cancellationToken);
        if (write.SealedBody is not null || write.SealedFiles is not null)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest, "sealedBody and sealedFiles are a private entry's; write body and attachments, or set private.");

        // The files are the person's own uploads, kept with the entry, and the entry's own files it keeps, named by their
        // ids; the uploads themselves expire unused. An entry that was private and is written in clear keeps none of its
        // sealed files unless the write names uploads.
        List<(Llm.Models.MemoryFile File, byte[] Bytes)>? files = current is { Private: true } && write.Attachments is null ? [] : null;
        if (write.Attachments is { } ids)
        {
            files = [];
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                if (current is { Private: false } && (current.Files ?? []).FirstOrDefault(f => f.Id == id) is { } own
                    && await _memories.ReadFileAsync(subject, plugin, sanitized, id, cancellationToken) is { } ownBytes)
                {
                    files.Add((own, ownBytes));
                    continue;
                }

                var stored = await _attachments.GetAsync(plugin, id, cancellationToken);
                if (stored is null || stored.Owner != ConversationKeys.ScopeOf(subject))
                    return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, $"No upload of this person's has the id {id}.");
                var attachment = stored.Attachment;
                var read = stored.Read();
                files.Add((PageBook.FileOf(attachment.Id, attachment.Name, attachment, read), read));
            }
        }

        if (Full(plugin, subject, (files ?? []).Where(f => current?.Files?.Any(own => own.Id == f.File.Id) != true).Sum(f => (long)f.Bytes.Length)) is { } full)
            return Answer<MemoryEntry>.Refused(full.Error, full.Message);

        // Where it came from: a Remember names its conversation and message, and a correction keeps what the entry had.
        var (origin, source, kept) = (current?.Origin, current?.Source, current?.Kept ?? false);
        if (write.From is { } from)
        {
            var found = await KeptFromAsync(plugin, subject, from, cancellationToken);
            if (found.Refusal is { } refusal)
                return Answer<MemoryEntry>.Refused(refusal);
            (origin, source, kept) = (ConversationKeys.Of(subject, from.Conversation), found.Value, true);
        }

        var body = WithDocumentText(write.Body?.Trim() ?? "", files);
        var today = DateOnly.FromDateTime(_turns.Now.UtcDateTime);
        // A correction that leaves the files as they are keeps their reading, and the day a reading proposed while the last
        // day stands as it was.
        var sameFiles = current is not null
            && (write.Attachments is null
                || (files is not null && files.Select(f => f.File.Id).ToHashSet(StringComparer.Ordinal)
                    .SetEquals((current.Files ?? []).Select(f => f.Id))));
        // A line with nothing kept behind it has no hash: two such lines are two things the person wrote.
        var hash = sameFiles && body == current!.Body
            ? current.Hash
            : body.Length == 0 && files is not { Count: > 0 } ? null : MemoryHash(body, files?.Select(f => f.Bytes));
        // The same thing shared again moves the entry that holds it to the top rather than keeping it twice.
        if (hash is not null && current is null
            && (await _memories.ListAsync(subject, plugin, cancellationToken)).FirstOrDefault(m => m.Hash == hash) is { } same)
        {
            // It came from here as well, which is remembered with it.
            var moved = same with { WrittenAt = _turns.Now, Origin = origin ?? same.Origin, Source = origin is null ? same.Source : source };
            await _memories.WriteAsync(subject, moved, cancellationToken);
            return Answer<MemoryEntry>.Of(MemoryEntryOf(subject, moved, today));
        }

        var record = new Llm.Models.MemoryRecord(
            sanitized, summary, body, _turns.Now, origin, plugin, source, Until: until, Always: write.Always ?? true,
            Files: files?.Select(f => f.File).ToList(), Hash: hash, ReadAt: sameFiles ? current!.ReadAt : null)
        {
            Kept = kept,
            Page = current?.Page ?? false,
            ProposedDay = sameFiles && current!.Until == until ? current.ProposedDay : null,
        };
        if (files is null)
            await _memories.WriteAsync(subject, record, cancellationToken);
        else
            await _memories.WriteWithFilesAsync(subject, record, files.ToDictionary(f => f.File.Id, f => f.Bytes), cancellationToken);
        if (current?.Until != until)
            await _proposals.FollowAsync(plugin, subject, record, cancellationToken);
        return Answer<MemoryEntry>.Of(MemoryEntryOf(subject,
            await _memories.GetAsync(subject, plugin, sanitized, cancellationToken) ?? record, today));
    }

    // The message or answer a person kept with Remember, in one of their own conversations: a turn's message was sent when it
    // started, its answer written when it completed. A turn still running has no record yet, and is kept as of now.
    private async Task<Answer<Llm.Models.MemorySource>> KeptFromAsync(
        string plugin, string subject, MemoryShare from, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(from.Conversation))
            return Answer<Llm.Models.MemorySource>.Refused(HarnessErrors.BadRequest, "from names the conversation it was kept in.");
        var kind = from.Kind switch
        {
            Llm.Models.MemorySource.Message => Llm.Models.MemorySource.Message,
            Llm.Models.MemorySource.Answer => Llm.Models.MemorySource.Answer,
            _ => null,
        };
        if (kind is null)
            return Answer<Llm.Models.MemorySource>.Refused(HarnessErrors.BadRequest, "from.kind is message or answer.");
        if (from.RecordId is not { } recordId)
            return Answer<Llm.Models.MemorySource>.Of(new Llm.Models.MemorySource(kind, _turns.Now));

        var history = await _conversations.GetHistoryAsync(plugin, ConversationKeys.Of(subject, from.Conversation), cancellationToken);
        if (history.FirstOrDefault(e => e.Id == recordId)?.Turn is not { } turn)
            return Answer<Llm.Models.MemorySource>.Refused(
                HarnessErrors.BadRequest, $"The conversation {from.Conversation} of this person's holds no turn {recordId}.");
        return Answer<Llm.Models.MemorySource>.Of(kind == Llm.Models.MemorySource.Message
            ? new Llm.Models.MemorySource(kind, turn.StartedAt, recordId, turn.MessageId)
            : new Llm.Models.MemorySource(kind, turn.CompletedAt, recordId));
    }

    // A private entry: its summary in clear, its text and files as the host sealed them. Nothing of what the key held in
    // clear stays (the store erases it), and the recall results that showed it in clear are rewritten.
    private async Task<Answer<MemoryEntry>> WritePrivateAsync(
        string plugin, string subject, string key, string summary, DateOnly? until, MemoryWrite write,
        Llm.Models.MemoryRecord? current, CancellationToken cancellationToken)
    {
        if (!_options.PrivateMemory)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest,
                "Private entries are kept only where the person's device seals them, and this harness has no device to seal them.");
        if (!string.IsNullOrEmpty(write.Body) || write.Attachments is not null)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest, "A private entry's text and files come sealed, in sealedBody and sealedFiles; leave body and attachments out.");

        var problems = new List<string>();
        foreach (var (file, i) in (write.SealedFiles ?? []).Select((f, i) => (f, i)))
        {
            if (string.IsNullOrWhiteSpace(file.Name))
                problems.Add($"sealedFiles[{i}].name is required.");
            if (string.IsNullOrWhiteSpace(file.MimeType))
                problems.Add($"sealedFiles[{i}].mimeType is required.");
            if (file.Kind is not (TurnAttachment.Image or TurnAttachment.Text or TurnAttachment.Document))
                problems.Add($"sealedFiles[{i}].kind is image, text or document.");
            if (file.Bytes is not { Length: > 0 })
                problems.Add($"sealedFiles[{i}].bytes is required.");
        }

        if (problems.Count > 0)
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, problems: problems);

        // What a private entry had sealed stays unless the write gives it again; a clear entry's text and files never do.
        var keeps = current is { Private: true };
        var record = new Llm.Models.MemoryRecord(
            key, summary, "", _turns.Now, Origin: null, plugin, Until: until, Always: false,
            Files: write.SealedFiles is null && keeps ? null : [])
        {
            Private = true,
            Sealed = write.SealedBody ?? (keeps ? current!.Sealed : null),
        };
        if (write.SealedFiles is { } sealedFiles)
        {
            var files = sealedFiles
                .Select(f => (File: new Llm.Models.MemoryFile("mem_" + Guid.NewGuid().ToString("N"), f.Kind, f.Name.Trim(), f.MimeType.Trim(), f.Bytes.LongLength), f.Bytes))
                .ToList();
            record = record with { Files = [.. files.Select(f => f.File)] };
            await _memories.WriteWithFilesAsync(subject, record, files.ToDictionary(f => f.File.Id, f => f.Bytes), cancellationToken);
        }
        else if (keeps)
        {
            await _memories.WriteAsync(subject, record, cancellationToken);
        }
        else
        {
            await _memories.WriteWithFilesAsync(subject, record, new Dictionary<string, byte[]>(), cancellationToken);
        }

        if (current?.Until != until)
            await _proposals.FollowAsync(plugin, subject, record, cancellationToken);

        return Answer<MemoryEntry>.Of(MemoryEntryOf(subject,
            await _memories.GetAsync(subject, plugin, key, cancellationToken) ?? record, DateOnly.FromDateTime(_turns.Now.UtcDateTime)));
    }

    /// <summary>
    /// A private entry's text and files as its device sealed them, for that device to open: <c>not-found</c> when the
    /// person holds no such entry, <c>bad-request</c> when it is not private.
    /// </summary>
    public async Task<Answer<MemorySealedContent>> ReadSealedMemoryAsync(
        string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject) || MemoryKey.Sanitize(key) is not { } sanitized
            || await _memories.GetAsync(subject, plugin, sanitized, cancellationToken) is not { } entry)
            return Answer<MemorySealedContent>.Refused(HarnessErrors.NotFound, "There is no such memory.");
        if (!entry.Private)
            return Answer<MemorySealedContent>.Refused(HarnessErrors.BadRequest, "That memory is not private; its text and files are in clear.");

        var files = new List<MemoryFileBytes>();
        foreach (var file in entry.Files ?? [])
        {
            if (await _memories.ReadFileAsync(subject, plugin, sanitized, file.Id, cancellationToken) is { } bytes)
                files.Add(new MemoryFileBytes { Id = file.Id, Bytes = bytes });
        }

        return Answer<MemorySealedContent>.Of(new MemorySealedContent { Body = entry.Sealed, Files = files });
    }

    /// <summary>
    /// The host's answer to a turn's <c>memory.open</c>: the private entry opened for that turn, or why it stays closed.
    /// </summary>
    public HarnessError? OpenMemory(string plugin, string turnId, string callId, MemoryOpening opening)
    {
        if (_turns.Find(plugin, turnId) is not { } turn)
            return Error(HarnessErrors.TurnUnknown);
        if (opening.Refused is { } refused ? !MemoryOpenRefusals.All.Contains(refused) : opening.Body is null)
            return Error(
                HarnessErrors.BadRequest,
                $"An answer gives body (and pictures), or refused as one of {string.Join(", ", MemoryOpenRefusals.All)}.");
        return OutcomeOf(turn.Open(callId, opening));
    }

    /// <summary>
    /// Reads the pictures of one of <paramref name="plugin"/>'s memory entries with the model, writing their text into the
    /// body and what they are into the summary (<see cref="MemoryReading"/>); an entry with no pictures answers as it is.
    /// </summary>
    public async Task<Answer<MemoryEntry>> ReadMemoryAsync(string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject) || MemoryKey.Sanitize(key) is not { } sanitized)
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "A memory's person and key are required.");
        var family = _registry.Current(plugin)?.Family;
        var read = await _reading.ReadAsync(plugin, subject, sanitized, family, cancellationToken);
        return read.Refusal is { } refusal
            ? new Answer<MemoryEntry>(null, refusal)
            : Answer<MemoryEntry>.Of(MemoryEntryOf(subject, read.Value!, DateOnly.FromDateTime(_turns.Now.UtcDateTime)));
    }

    /// <summary>
    /// The person's answer to the day a reading of one of <paramref name="plugin"/>'s entries proposed (<see cref="MemoryProposals"/>):
    /// accepted, the entry holds until the day and a reminder falls due the day before; declined, the entry stays as it was.
    /// </summary>
    public async Task<Answer<MemoryEntry>> AnswerMemoryProposalAsync(
        string plugin, string subject, string key, MemoryProposalAnswer answer, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject) || MemoryKey.Sanitize(key) is not { } sanitized)
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "A memory's person and key are required.");
        DateOnly? day = null;
        if (!string.IsNullOrWhiteSpace(answer.Day))
        {
            if (!DateOnly.TryParseExact(answer.Day.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var chosen))
                return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "day is a day written yyyy-MM-dd.");
            day = chosen;
        }

        var answered = await _proposals.AnswerAsync(plugin, subject, sanitized, answer.Accept, day, cancellationToken);
        return answered.Refusal is { } refusal
            ? new Answer<MemoryEntry>(null, refusal)
            : Answer<MemoryEntry>.Of(MemoryEntryOf(subject, answered.Value!, DateOnly.FromDateTime(_turns.Now.UtcDateTime)));
    }

    /// <summary>
    /// Ends one of <paramref name="plugin"/>'s entries today, as the person asked ("done with it"): it holds until today in the
    /// person's zone, its proposal is answered, and the reminder it was owed is settled.
    /// </summary>
    public async Task<Answer<MemoryEntry>> EndMemoryAsync(string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject) || MemoryKey.Sanitize(key) is not { } sanitized)
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "A memory's person and key are required.");
        var ended = await _proposals.EndTodayAsync(plugin, subject, sanitized, cancellationToken);
        return ended.Refusal is { } refusal
            ? new Answer<MemoryEntry>(null, refusal)
            : Answer<MemoryEntry>.Of(MemoryEntryOf(subject, ended.Value!, DateOnly.FromDateTime(_turns.Now.UtcDateTime)));
    }

    /// <summary>The bytes of a file kept with one of <paramref name="plugin"/>'s memory entries of the person.</summary>
    public async Task<Answer<MemoryFileContent>> ReadMemoryFileAsync(
        string plugin, string subject, string key, string fileId, CancellationToken cancellationToken)
    {
        if (IsPerson(subject) && MemoryKey.Sanitize(key) is { } sanitized
            && await _memories.GetAsync(subject, plugin, sanitized, cancellationToken) is { Files: { } files }
            && files.FirstOrDefault(f => f.Id == fileId) is { } file
            && await _memories.ReadFileAsync(subject, plugin, sanitized, fileId, cancellationToken) is { } bytes)
            return Answer<MemoryFileContent>.Of(new MemoryFileContent(file.MimeType, bytes));
        return Answer<MemoryFileContent>.Refused(HarnessErrors.NotFound, "That memory holds no such file.");
    }

    // The body a write gave, then the text of each document it keeps, page by page under the line that names the page, and
    // under the document's name when it keeps more than one. A document with no text layer, a scan, adds nothing: its pages
    // are pictures, and the harness reads no PDF page as a picture. Nor does one whose text the body already holds, as the
    // body of a private entry written in clear again does.
    private static string WithDocumentText(string body, List<(Llm.Models.MemoryFile File, byte[] Bytes)>? files)
    {
        var documents = (files ?? [])
            .Where(f => f.File.Kind == TurnAttachment.Document)
            .Select(f => (f.File.Name, Pages: Llm.Models.DocumentText.Pages(f.Bytes)))
            .Where(d => d.Pages is { } pages && !Llm.Models.DocumentText.IsScan(pages)
                && !body.Contains(Llm.Models.DocumentText.Join(pages), StringComparison.Ordinal))
            .ToList();
        if (documents.Count == 0)
            return body;

        var parts = new List<string>();
        if (body.Length > 0)
            parts.Add(body);
        foreach (var (name, pages) in documents)
            parts.Add(documents.Count == 1 ? Llm.Models.DocumentText.Join(pages!) : $"{name}:\n{Llm.Models.DocumentText.Join(pages!)}");
        return string.Join("\n\n", parts);
    }

    // What an entry holds, hashed: its body and each file's bytes, in order.
    private static string MemoryHash(string body, IEnumerable<byte[]>? files)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(body));
        foreach (var bytes in files ?? [])
        {
            hash.AppendData(BitConverter.GetBytes(bytes.LongLength));
            hash.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Embeds up to <paramref name="limit"/> of <paramref name="plugin"/>'s entries for the person that have no vector of what
    /// they say now, so a request finds them by meaning: the host's work while nothing else needs its embedder. Answers how
    /// many it embedded and how many still wait; with no embedder ready it embeds none.
    /// </summary>
    public async Task<Answer<MemoryEmbedding>> EmbedMemoriesAsync(string plugin, string subject, int limit, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject))
            return Answer<MemoryEmbedding>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var (embedded, waiting) = await _person.Search.EmbedWaitingAsync(subject, plugin, limit, cancellationToken);
        return Answer<MemoryEmbedding>.Of(new MemoryEmbedding(embedded, waiting));
    }

    /// <summary>The jobs the assistant's models do and what fills each, as last measured (<see cref="Models.ModelJobCatalog"/>).</summary>
    public Task<ModelJobList> ModelsAsync(CancellationToken cancellationToken) => _models.ListAsync(cancellationToken);

    /// <summary>Forgets a memory of <paramref name="plugin"/>'s; forgetting what is already forgotten is the state asked for.</summary>
    public async Task<HarnessError?> ForgetMemoryAsync(string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (!IsPerson(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");
        // A memory is the agent's own: a key it holds no line under is already forgotten.
        if (MemoryKey.Sanitize(key) is { } sanitized)
            await _memories.ForgetAsync(subject, plugin, sanitized, null, cancellationToken);
        return null;
    }

    // ---- the agent's knowledge ----------------------------------------------------------------

    private Knowledge.KnowledgeBook KnowledgeOf(string plugin) => new(_memories, plugin, () => _turns.Now, _person.Knowledge);

    private Knowledge.AgentKnowledge Knowledge => _person.Knowledge;

    /// <summary>The agents of the host and what each one's knowledge holds, for the operators' view of all of them.</summary>
    public async Task<KnowledgeAgentList> KnowledgeAgentsAsync(IEnumerable<(string Id, string Title)> agents, CancellationToken cancellationToken)
    {
        var list = new List<KnowledgeAgent>();
        foreach (var (id, title) in agents)
        {
            var (sources, documents) = await Knowledge.CountsAsync(id, cancellationToken);
            list.Add(new KnowledgeAgent
            {
                Agent = id, Title = title, Sources = sources, Documents = documents,
                Drafts = (await KnowledgeOf(id).DraftsAsync(cancellationToken)).WriteUps.Count,
            });
        }

        return new KnowledgeAgentList { Agents = list };
    }

    /// <summary>The sources of <paramref name="plugin"/>'s knowledge: its folder, then the directories added to it.</summary>
    public async Task<KnowledgeSourceList> KnowledgeAsync(string plugin, string title, CancellationToken cancellationToken) => new()
    {
        Agent = plugin,
        Title = title,
        Sources = await Knowledge.SourcesAsync(plugin, cancellationToken),
        Drafts = (await KnowledgeOf(plugin).DraftsAsync(cancellationToken)).WriteUps.Count,
    };

    /// <summary>The machine's directories under <paramref name="path"/>.</summary>
    public Task<Answer<KnowledgeBrowse>> KnowledgeBrowseAsync(string plugin, string? path, CancellationToken cancellationToken) =>
        Knowledge.BrowseAsync(plugin, path, cancellationToken);

    /// <summary>Adds a directory of the machine to the knowledge, read only.</summary>
    public Task<Answer<KnowledgeSource>> KnowledgeAddDirectoryAsync(
        string plugin, string by, KnowledgeDirectoryAdd add, CancellationToken cancellationToken) =>
        Knowledge.AddDirectoryAsync(plugin, by, add, cancellationToken);

    /// <summary>Removes an added directory from the knowledge; the directory is untouched.</summary>
    public Task<HarnessError?> KnowledgeRemoveSourceAsync(string plugin, string source, CancellationToken cancellationToken) =>
        Knowledge.RemoveDirectoryAsync(plugin, source, cancellationToken);

    /// <summary>Reads a source, or one file of it, again; the runner's pass follows.</summary>
    public Task<HarnessError?> KnowledgeReadAgainAsync(string plugin, string source, string? path, CancellationToken cancellationToken) =>
        Knowledge.ReadAgainAsync(plugin, source, path, cancellationToken);

    /// <summary>A folder of a source: its folders, a page of its documents, and what was removed there.</summary>
    public Task<Answer<KnowledgeEntryList>> KnowledgeEntriesAsync(
        string plugin, string source, string? path, int offset, int limit, CancellationToken cancellationToken) =>
        Knowledge.EntriesAsync(plugin, source, path, offset, limit, cancellationToken);

    /// <summary>One document of a source.</summary>
    public Task<Answer<KnowledgeDocument>> KnowledgeDocumentAsync(string plugin, string source, string? path, CancellationToken cancellationToken) =>
        Knowledge.DocumentAsync(plugin, source, path, cancellationToken);

    /// <summary>Sets the labels of a source, a folder or a document.</summary>
    public Task<HarnessError?> KnowledgeLabelsAsync(string plugin, string source, KnowledgeLabels labels, CancellationToken cancellationToken) =>
        Knowledge.SetLabelsAsync(plugin, source, labels, cancellationToken);

    /// <summary>Takes a file or folder out of a source; it stays on disk.</summary>
    public Task<HarnessError?> KnowledgeRemoveAsync(string plugin, string by, string source, string? path, CancellationToken cancellationToken) =>
        Knowledge.RemoveAsync(plugin, by, source, path, cancellationToken);

    /// <summary>Puts a removed file or folder back.</summary>
    public Task<HarnessError?> KnowledgePutBackAsync(string plugin, string source, string? path, CancellationToken cancellationToken) =>
        Knowledge.PutBackAsync(plugin, source, path, cancellationToken);

    /// <summary>An operator's description of a picture or other file.</summary>
    public Task<HarnessError?> KnowledgeDescribeAsync(string plugin, string source, KnowledgeDescription description, CancellationToken cancellationToken) =>
        Knowledge.DescribeAsync(plugin, source, description, cancellationToken);

    /// <summary>Deletes a file's description.</summary>
    public Task<HarnessError?> KnowledgeForgetDescriptionAsync(string plugin, string source, string? path, CancellationToken cancellationToken) =>
        Knowledge.ForgetDescriptionAsync(plugin, source, path, cancellationToken);

    /// <summary>A new folder in the agent's folder.</summary>
    public Task<HarnessError?> KnowledgeNewFolderAsync(string plugin, string? path, CancellationToken cancellationToken) =>
        Knowledge.NewFolderAsync(plugin, path, cancellationToken);

    /// <summary>A new Markdown document in the agent's folder.</summary>
    public Task<Answer<KnowledgeDocumentRow>> KnowledgeNewDocumentAsync(
        string plugin, string by, KnowledgeDocumentWrite write, CancellationToken cancellationToken) =>
        Knowledge.NewDocumentAsync(plugin, by, write, cancellationToken);

    /// <summary>Replaces a Markdown document of the agent's folder.</summary>
    public Task<Answer<KnowledgeDocumentRow>> KnowledgeEditDocumentAsync(
        string plugin, string by, KnowledgeDocumentWrite write, CancellationToken cancellationToken) =>
        Knowledge.EditDocumentAsync(plugin, by, write, cancellationToken);

    /// <summary>A file's bytes as a new file of the agent's folder.</summary>
    public Task<Answer<KnowledgeDocumentRow>> KnowledgeUploadAsync(
        string plugin, string by, string? folder, string? name, byte[] bytes, CancellationToken cancellationToken) =>
        Knowledge.UploadAsync(plugin, by, folder, name, bytes, cancellationToken);

    /// <summary>The write-ups of <paramref name="plugin"/>'s knowledge that wait for confirmation, newest first.</summary>
    public async Task<Answer<KnowledgeDrafts>> KnowledgeDraftsAsync(string plugin, CancellationToken cancellationToken) =>
        Answer<KnowledgeDrafts>.Of(await KnowledgeOf(plugin).DraftsAsync(cancellationToken));

    /// <summary>Writes the draft <paramref name="key"/> of <paramref name="plugin"/>'s knowledge as a person changed it.</summary>
    public Task<Answer<KnowledgeSection>> WriteKnowledgeAsync(
        string plugin, string key, KnowledgeWrite write, CancellationToken cancellationToken) =>
        KnowledgeOf(plugin).WriteAsync(key, write, cancellationToken);

    /// <summary>Confirms a write-up: it is written as a Markdown document into <paramref name="folder"/> of the agent's folder.</summary>
    public Task<Answer<KnowledgeDocumentRow>> ConfirmWriteUpAsync(string plugin, string id, string folder, CancellationToken cancellationToken) =>
        KnowledgeOf(plugin).ConfirmAsync(id, folder, cancellationToken);

    /// <summary>Drops every draft of a write-up.</summary>
    public async Task<HarnessError?> DiscardWriteUpAsync(string plugin, string id, CancellationToken cancellationToken)
    {
        await KnowledgeOf(plugin).DiscardAsync(id, cancellationToken);
        return null;
    }

    /// <summary>
    /// One bounded pass of the knowledge's runner over <paramref name="plugin"/>'s sources, or every agent's: it reads what
    /// changed, embeds what waits, and describes at most <paramref name="pictures"/> pictures while <paramref name="mayDescribe"/> holds.
    /// </summary>
    public Task<Knowledge.KnowledgePass> KnowledgePassAsync(
        string? plugin, int pictures, Func<bool>? mayDescribe, CancellationToken cancellationToken) =>
        _knowledgeRunner.RunAsync(plugin, pictures > 0, pictures, mayDescribe, cancellationToken);

    internal MemoryEntry MemoryEntryOf(string subject, Llm.Models.MemoryRecord memory, DateOnly today, IReadOnlySet<string>? mayHold = null) => new()
    {
        Key = memory.Key,
        Summary = memory.Summary,
        Body = memory.Body,
        Until = memory.Until?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Expired = memory.ExpiredOn(today),
        Always = memory.Always,
        // Nothing reads a private entry's sealed pictures, so it waits on no reading.
        Read = memory.UnreadPictures.Count == 0,
        Private = memory.Private,
        ProposedDay = memory.ProposedDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Files = [.. (memory.Files ?? []).Select(f => new MemoryFileInfo
        {
            Id = f.Id, Kind = f.Kind, Name = f.Name, MimeType = f.MimeType, Size = f.Size,
        })],
        WrittenAt = memory.WrittenAt,
        Source = memory.Origin is null || memory.Kept ? "person" : "conversation",
        Plugin = memory.Plugin,
        From = ConversationShapes.SourceOf(memory.Source),
        Conversation = memory.Origin is { } origin ? ConversationKeys.Split(origin)?.ConversationId : null,
        PastMayHold = (mayHold ?? PastMayHold(memory.Plugin, subject, memory.Key)).Contains(memory.Key) ? true : null,
    };

    // ---- what the assistant knows of the person -----------------------------------------------

    /// <summary>
    /// What <paramref name="plugin"/> reads of the person: the fields its profile reads, and those that hold
    /// something. A plugin with no profile registered reads the core fields.
    /// </summary>
    public async Task<Answer<PersonProfile>> ReadPersonAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<PersonProfile>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        return Answer<PersonProfile>.Of(await _person.ReadAsync(ProfileOf(plugin), subject, cancellationToken));
    }

    /// <summary>Sets a field of the person's profile that <paramref name="plugin"/> reads, as the person wrote it.</summary>
    public async Task<Answer<PersonFact>> WritePersonFactAsync(
        string plugin, string subject, string key, PersonFactWrite write, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<PersonFact>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var fields = PersonFieldCatalog.For(ProfileOf(plugin));
        if (fields.FirstOrDefault(f => f.Key == key) is not { } field)
            return Answer<PersonFact>.Refused(HarnessErrors.NotFound, $"There is no field '{key}'.");

        PersonFactRecord record;
        if (PersonFieldTypes.IsList(field.Field.Type))
        {
            var entries = PersonValues.Entries(field.Field, write.Entries ?? [], _personLimits);
            if (entries.IsFailure)
                return Answer<PersonFact>.Refused(HarnessErrors.BadRequest, entries.Error);
            record = new PersonFactRecord(field.StoreKey, null, entries.Value, _turns.Now, Origin: null, plugin);
        }
        else
        {
            var value = PersonValues.Value(field.Field, write.Value, _personLimits);
            if (value.IsFailure)
                return Answer<PersonFact>.Refused(HarnessErrors.BadRequest, value.Error);
            record = new PersonFactRecord(field.StoreKey, value.Value, null, _turns.Now, Origin: null, plugin);
        }

        // A list written empty holds nothing, as a cleared field does.
        if (record.Entries is { Count: 0 })
            await _personStore.ClearFactAsync(subject, field.StoreKey, cancellationToken);
        else
            await _personStore.WriteFactAsync(subject, record, cancellationToken);
        return Answer<PersonFact>.Of(PersonKnowledge.FactOf(field, record));
    }

    /// <summary>Clears a field of the person's profile; clearing what holds nothing is the state asked for.</summary>
    public async Task<HarnessError?> ClearPersonFactAsync(string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");
        if (PersonFieldCatalog.For(ProfileOf(plugin)).FirstOrDefault(f => f.Key == key) is not { } field)
            return Error(HarnessErrors.NotFound, $"There is no field '{key}'.");
        await _personStore.ClearFactAsync(subject, field.StoreKey, cancellationToken);
        return null;
    }

    // The profile a plugin's person routes read under: the one it used last, or none, which reads the core fields.
    private PluginProfile ProfileOf(string plugin) => _registry.Current(plugin)?.Profile ?? new PluginProfile { Id = plugin };

    // ---- saved approvals ----------------------------------------------------------------------

    /// <summary>
    /// The rules a person's turns run under: the agent's definition's, and what the person approved with <c>always</c>. A tool
    /// an operator switched off is not offered at all, so its rule is not among them.
    /// </summary>
    public async Task<PermissionList> ListApprovalsAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        var saved = await _approvals.ListAsync(plugin, subject, cancellationToken);
        var rules = _registry.Given(plugin)?.Permissions ?? [];
        return new PermissionList
        {
            Rules = AsksOfTheShell(rules) ? [.. rules, Shell.ShellTool.AskRule] : rules,
            Always = Shell.AlwaysAskBook.Listed(_options.Shell, saved),
            Approvals =
            [
                .. saved.Where(a => !Shell.AlwaysAskBook.Holds(a)).Select(a => new SavedApproval
                {
                    Id = a.Id, Permission = a.Permission, Pattern = a.Pattern, Title = a.Title, CreatedAt = a.CreatedAt,
                }),
            ],
        };
    }

    /// <summary>
    /// Whether a command that always asks does so for the person in the project's folder: <c>404</c> for a rule this host has not,
    /// <c>400</c> for one that cannot be switched off.
    /// </summary>
    public async Task<HarnessError?> SetAlwaysAskAsync(string plugin, string subject, string rule, bool asks, CancellationToken cancellationToken)
    {
        var listed = Shell.AlwaysAskBook.Listed(_options.Shell, [])?.FirstOrDefault(r => r.Rule == rule);
        if (listed is null)
            return Error(HarnessErrors.NotFound, "There is no such rule here.");
        if (listed.Folder is null)
            return asks ? null : Error(HarnessErrors.BadRequest, $"\"{listed.Title}\" always asks: it cannot be switched off.");

        await Shell.AlwaysAskBook.SetAsync(_approvals, plugin, subject, listed, asks, _turns.Now, cancellationToken);
        return null;
    }

    /// <summary>Withdraws one of the person's saved approvals.</summary>
    public async Task<HarnessError?> RemoveApprovalAsync(string plugin, string subject, string id, CancellationToken cancellationToken) =>
        await _approvals.RemoveAsync(plugin, subject, id, cancellationToken) ? null : Error(HarnessErrors.NotFound);

    // ---- commands ------------------------------------------------------------------------------

    /// <summary>The commands that run in a person's conversation, and those of its background that ended while this harness runs.</summary>
    public ShellCommandList ShellCommands(string plugin, string subject, string conversationId) =>
        _shell?.Of(plugin, subject, conversationId) ?? new();

    /// <summary>What one of them printed from byte <paramref name="after"/> on; <c>404</c> when nothing of it is kept.</summary>
    public Answer<ShellOutputPart> ShellOutput(string plugin, string subject, string conversationId, string commandId, long after) =>
        _shell?.OutputOf(plugin, subject, conversationId, commandId, after) is { } part
            ? Answer<ShellOutputPart>.Of(part)
            : Answer<ShellOutputPart>.Refused(HarnessErrors.NotFound, "There is no such command, or what it printed is not kept any more.");

    /// <summary>The person stops one of them; <c>404</c> when it does not run.</summary>
    public async Task<HarnessError?> StopShellCommandAsync(string plugin, string subject, string conversationId, string commandId) =>
        _shell is not null && await _shell.StopByPersonAsync(plugin, subject, conversationId, commandId)
            ? null
            : Error(HarnessErrors.NotFound, "That command does not run.");

    /// <summary>The person names a conversation, or takes its name back with a blank one; <c>404</c> when there is none.</summary>
    public async Task<HarnessError?> NameConversationAsync(
        string plugin, string subject, string conversationId, string title, CancellationToken cancellationToken)
    {
        if (!await _conversations.NameAsync(plugin, ConversationKeys.Of(subject, conversationId), title, _turns.Now, cancellationToken))
            return Error(HarnessErrors.NotFound, "There is no such conversation.");
        _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = conversationId, Change = ConversationChanges.Named });
        return null;
    }

    // ---- monitors -----------------------------------------------------------------------------

    /// <summary>A person's conversation's monitors, ended ones included, oldest first.</summary>
    public async Task<MonitorList> ConversationMonitorsAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        new() { Monitors = _turns.Monitors is { } monitors ? await monitors.OfAsync(plugin, subject, conversationId, cancellationToken) : [] };

    /// <summary>Every monitor of the person's under the plugin that still stands, then those that ended in the last day.</summary>
    public async Task<MonitorList> MonitorsAsync(string plugin, string subject, CancellationToken cancellationToken) =>
        new() { Monitors = _turns.Monitors is { } monitors ? await monitors.OfPersonAsync(plugin, subject, cancellationToken) : [] };

    /// <summary>The person stops one of their monitors; <c>404</c> when they hold no standing one of that id.</summary>
    public async Task<HarnessError?> StopMonitorAsync(string plugin, string subject, string monitorId, CancellationToken cancellationToken) =>
        _turns.Monitors is { } monitors
        && await monitors.StopAsync(plugin, subject, monitorId, Monitors.MonitorBook.StoppedByThePerson, cancellationToken) is not null
            ? null
            : Error(HarnessErrors.NotFound);

    /// <summary>The person takes up again a monitor they stopped or whose time ran out; <c>404</c> when there is none of that id to take up.</summary>
    public async Task<HarnessError?> ResumeMonitorAsync(string plugin, string subject, string monitorId, CancellationToken cancellationToken) =>
        _turns.Monitors is { } monitors && await monitors.ResumeAsync(plugin, subject, monitorId, cancellationToken) is not null
            ? null
            : Error(HarnessErrors.NotFound);

    // ---- the clocks and the signals -----------------------------------------------------------

    /// <summary>
    /// One round of what the hosted harness does on a timer: says on the person's stream that each notice that is due is, and says
    /// that work may be waiting (<see cref="WorkChanged"/>) when a wait of sub-agents' reports has ended since the last round.
    /// Answers when the next of either falls due, or null when none does. An embedding app that runs no clock of its own calls it
    /// when it opens and at the time it answered.
    /// </summary>
    public async Task<DateTimeOffset?> TickClocksAsync(CancellationToken cancellationToken = default)
    {
        var now = _turns.Now;
        var since = new DateTimeOffset(Interlocked.Exchange(ref _ticked, now.UtcTicks), TimeSpan.Zero);
        foreach (var plugin in _turns.ReportWaits().Where(w => w.Until > since && w.Until <= now).Select(w => w.Plugin).Distinct())
            _turns.WorkMayStart(plugin);

        var next = await NextWorkAsync(null, cancellationToken);
        return _notices.PublishDue(now) is { } notice && (next is null || notice < next) ? notice : next;
    }

    // When the clocks last ran a round, in UTC ticks; 0 before the first.
    private long _ticked;

    /// <summary>
    /// What changed since the last call, waiting up to <paramref name="wait"/> when nothing has yet: an embedding app's way of
    /// learning that work may be waiting, that the next due time may have moved, or that a notice is due (<see cref="HarnessSignal"/>).
    /// </summary>
    public Task<IReadOnlyList<HarnessSignal>> NextSignalsAsync(TimeSpan wait, CancellationToken cancellationToken = default) =>
        _signals.NextAsync(wait, cancellationToken);

    /// <summary>
    /// What the running turns of <paramref name="plugin"/> ask of the app that embeds the harness, taken from what waits, for up to
    /// <paramref name="wait"/>. The app answers each on its own (<see cref="AnswerTool"/>, <see cref="OpenMemory"/>).
    /// </summary>
    public Task<IReadOnlyList<HostCall>> NextCallsAsync(string plugin, TimeSpan wait, CancellationToken cancellationToken = default) =>
        _hostCalls?.NextAsync(plugin, wait, cancellationToken) ?? Task.FromResult<IReadOnlyList<HostCall>>([]);

    /// <summary>
    /// Starts the turn of an input that waits in a conversation's inbox, as its person: a message that was held, a wake, a
    /// sub-agent's task or its report. An input that a turn has taken already is answered with that turn.
    /// </summary>
    /// <param name="work">The input, as <see cref="WorkAsync"/> lists it.</param>
    public Task<Answer<TurnStart>> StartWorkAsync(string plugin, QueuedWork work, CancellationToken cancellationToken = default) =>
        StartTurnAsync(
            plugin,
            new TurnRequest
            {
                MessageId = work.MessageId,
                ConversationId = work.ConversationId,
                Person = new TurnPerson { Subject = work.Subject, DisplayName = work.DisplayName },
                InputId = work.InputId,
            },
            cancellationToken);

    // ---- what the harness owes a person -------------------------------------------------------

    /// <summary>The person's notices that are due now, oldest first.</summary>
    public NoticeList Notices(string plugin, string subject) => new() { Notices = _notices.Due(plugin, subject) };

    /// <summary>Records a notice as told; <c>404 not-found</c> when the person has no such notice. Telling it again changes nothing.</summary>
    public HarnessError? NoticeTold(string plugin, string subject, string noticeId) =>
        _notices.Told(plugin, subject, noticeId) ? null : Error(HarnessErrors.NotFound, "There is no such notice.");

    // ---- a conversation's own rules -----------------------------------------------------------

    /// <summary>
    /// The rules <paramref name="conversationId"/> offers and which it allows: each permission the profile's defaults
    /// ask about under a title, in the profile's order, then every ask of the conversation.
    /// </summary>
    public async Task<ConversationRuleList> ListConversationRulesAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var standing = (await _conversations.GetRulesAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken))
            .ToDictionary(r => r.Permission, StringComparer.Ordinal);
        return new ConversationRuleList
        {
            Rules =
            [
                .. Offered(plugin).Select(o => standing.TryGetValue(o.Permission, out var s)
                    ? new ConversationRule { Permission = o.Permission, Title = o.Title, Allowed = s.Allowed, ChangedAt = s.At }
                    : new ConversationRule { Permission = o.Permission, Title = o.Title }),
            ],
        };
    }

    /// <summary>
    /// Allows one of a conversation's offered rules, or takes it back, and tells the person's surfaces. A rule now allowed
    /// lets the asks it covers that wait in the conversation go on. A permission the conversation does not offer is
    /// <c>400 bad-request</c>.
    /// </summary>
    public async Task<Answer<ConversationRuleList>> SetConversationRuleAsync(
        string plugin, string subject, string conversationId, ConversationRulePost post, CancellationToken cancellationToken)
    {
        var matching = Offered(plugin).Where(o => o.Permission == post.Permission).ToList();
        if (matching.Count == 0)
            return Answer<ConversationRuleList>.Refused(HarnessErrors.BadRequest, $"This conversation offers no rule for {post.Permission}.");

        var offered = matching[0];
        await _conversations.SetRuleAsync(
            plugin, ConversationKeys.Of(subject, conversationId), offered.Permission, offered.Title, post.Allowed,
            _turns.Now, cancellationToken);
        var rules = await ListConversationRulesAsync(plugin, subject, conversationId, cancellationToken);
        _events.Publish(plugin, subject, new RulesChanged(conversationId, rules.Rules));
        if (post.Allowed)
            await _turns.SettleAllowedAsync(plugin, subject, cancellationToken);
        return Answer<ConversationRuleList>.Of(rules);
    }

    // What a conversation of the plugin offers to allow: every default that asks and has a title, once per permission,
    // then the file changes when the agent's files are writable, and the shell where a command asks, when no default of its
    // own decides them, then every ask.
    private IEnumerable<(string Permission, string Title)> Offered(string plugin)
    {
        var profile = ProfileOf(plugin);
        var rules = profile.Permissions ?? [];
        var offered = rules
            .Where(r => r.Action == PermissionActions.Ask && !string.IsNullOrWhiteSpace(r.Title))
            .Select(r => (r.Permission, Title: r.Title!.Trim()));
        // Where the conversation has a mode, the mode decides them.
        if (profile.Mount is { Writable: true } && _registry.Modes(plugin).Count == 0)
            offered = offered.Concat(new[] { (BaseTools.Write, BaseTools.WriteRuleTitle), (BaseTools.Edit, BaseTools.EditRuleTitle) }
                .Where(f => !rules.Any(r => r.Permission == f.Item1 && r.Action != PermissionActions.Ask)));
        if (AsksOfTheShell(rules))
            offered = offered.Append((BaseTools.Shell, Shell.ShellTool.RuleTitle));
        return offered.DistinctBy(r => r.Permission, StringComparer.Ordinal).Append((ConversationRules.EveryAsk, ""));
    }

    // Whether each command of this host's shell asks the person, unless the agent's own rules decide it.
    private bool AsksOfTheShell(IReadOnlyList<PermissionRule> rules) =>
        _options.Shell is { Offered: true, Ask: Shell.ShellAsk.Every }
        && !rules.Any(r => r.Permission == BaseTools.Shell && r.Action != PermissionActions.Ask);

    // ---- checks -------------------------------------------------------------------------------

    private static List<string> TurnProblems(TurnRequest request)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(request.MessageId) || request.MessageId.Length > 200)
            problems.Add("messageId is required and at most 200 characters");
        if (string.IsNullOrWhiteSpace(request.ConversationId) || request.ConversationId.Length > 200)
            problems.Add("conversationId is required and at most 200 characters");
        else if (request.ConversationId.Contains('/'))
            problems.Add("conversationId may not contain '/', because the conversation routes carry it in the path");
        if (string.IsNullOrWhiteSpace(request.Person?.Subject))
            problems.Add("person.subject is required");
        else if (request.Person.Subject.Contains('/'))
            problems.Add("person.subject may not contain '/', because the person routes carry it in the path");
        if (request.Resume && request.Continue)
            problems.Add("a request either resumes a turn or continues one, not both");
        if (request.Delivery is { } delivery && !InputDeliveries.IsKnown(delivery))
            problems.Add("delivery is steer or queue");
        if (request.RewindThrough is { } rewindThrough)
        {
            if (rewindThrough < 0)
                problems.Add("rewindThrough is the recordId of the last turn kept, or 0 to keep none");
            if (request.Resume || request.Continue || request.InputId is not null)
                problems.Add("a rewind starts a turn of its own: it neither resumes nor continues one and is not a queued input's");
        }
        if (request.InputId is not null)
        {
            if (request.Resume || request.Continue)
                problems.Add("a queued input's turn neither resumes nor continues one");
            if (!string.IsNullOrWhiteSpace(request.Prompt) || request.Answers is { Count: > 0 } || request.Attachments is { Count: > 0 })
                problems.Add("a queued input's turn carries no prompt, answers or attachments: the input has its own");
        }
        else if (request.Resume)
        {
            if (!string.IsNullOrWhiteSpace(request.Prompt) || request.Answers is { Count: > 0 } || request.Attachments is { Count: > 0 })
                problems.Add("a request that resumes a turn carries no prompt, answers or attachments: the turn has its own");
        }
        else if (request.Continue)
        {
            if (!string.IsNullOrWhiteSpace(request.Prompt) || request.Answers is { Count: > 0 } || request.Attachments is { Count: > 0 })
                problems.Add("a request that continues a turn carries no prompt, answers or attachments: the turn has its own");
        }
        else if (string.IsNullOrWhiteSpace(request.Prompt) && request.Answers is not { Count: > 0 }
            && request.Attachments is not { Count: > 0 })
        {
            problems.Add("prompt is required unless answers or attachments are given");
        }

        problems.AddRange(AnswerText.Problems(request.Answers));
        if (request.Speak && !SpeechFormats.IsKnown(request.SpeechFormat))
            problems.Add($"speechFormat must be {SpeechFormats.Wav} or {SpeechFormats.Pcm}");
        if (request.TimeZone is not null && !TurnZone.IsKnown(request.TimeZone))
            problems.Add("timeZone must be an IANA time zone id this host knows, such as Europe/Madrid");
        return problems;
    }

    // A change is the answer of a reversible tool; an answer that failed holds none.
    private static List<string>? ResultProblems(HarnessTurn turn, string callId, ToolResultPost post)
    {
        if (post.Pending is not { } pending)
            return null;

        var problems = new List<string>();
        if (post.IsError)
            problems.Add("pending: a result that failed made no change");
        if (!pending.IsChange)
            problems.Add($"pending.kind is '{ConfirmationKinds.Change}'");
        if (turn.ToolOf(callId) is { } tool
            && turn.Profile.Profile.Tools.FirstOrDefault(t => t.Name == tool)?.Class != ToolClasses.Reversible)
            problems.Add($"pending: only a reversible tool makes a change, and {tool} is not one");
        if (string.IsNullOrWhiteSpace(pending.Handle) || pending.Handle.Length > 200)
            problems.Add("pending.handle is required and at most 200 characters");
        if (string.IsNullOrWhiteSpace(pending.Verb))
            problems.Add("pending.verb is required");
        if (string.IsNullOrWhiteSpace(pending.Subject))
            problems.Add("pending.subject is required");
        foreach (var edit in pending.Edits ?? [])
        {
            if (string.IsNullOrWhiteSpace(edit.Path) || edit.Path.Length > 512)
                problems.Add("pending.edits[].path is required and at most 512 characters");
            if ((edit.Before?.Length ?? 0) > ChangeEdit.MaxText || (edit.After?.Length ?? 0) > ChangeEdit.MaxText)
                problems.Add($"pending.edits[].before and .after are at most {ChangeEdit.MaxText} characters");
            if (edit.StartLine is < 1)
                problems.Add("pending.edits[].startLine is at least 1");
        }
        return problems;
    }

    private static List<string> AskProblems(PermissionAskPost post)
    {
        var problems = new List<string>();
        if (post.Patterns.Count > 50 || post.Patterns.Any(p => string.IsNullOrEmpty(p) || p.Length > 500))
            problems.Add("patterns: at most 50, each 1 to 500 characters");
        if (post.Always is { } always && (always.Count > 50 || always.Any(p => string.IsNullOrEmpty(p) || p.Length > 500)))
            problems.Add("always: at most 50, each 1 to 500 characters");
        if (post.Title.Length > 200)
            problems.Add("title is at most 200 characters");
        if (post.Summary is { Length: > 2000 })
            problems.Add("summary is at most 2000 characters");
        foreach (var edit in post.Edits ?? [])
        {
            if (string.IsNullOrWhiteSpace(edit.Path) || edit.Path.Length > 512)
                problems.Add("edits[].path is required and at most 512 characters");
            if ((edit.Before?.Length ?? 0) > ChangeEdit.MaxText || (edit.After?.Length ?? 0) > ChangeEdit.MaxText)
                problems.Add($"edits[].before and .after are at most {ChangeEdit.MaxText} characters");
        }
        return problems;
    }

    private static HarnessError? OutcomeOf(CallOutcome outcome) => outcome switch
    {
        CallOutcome.Accepted => null,
        CallOutcome.Unknown => Error(HarnessErrors.CallUnknown),
        _ => Error(HarnessErrors.CallClosed),
    };

    internal static HarnessError Error(string code, string? message = null, IReadOnlyList<string>? problems = null) =>
        new() { Error = code, Message = message, Problems = problems };
}

/// <summary>A branch of a conversation, and whether this request made it rather than found it.</summary>
public sealed record Branched(ConversationInfo Conversation, bool Created);

/// <summary>An answer of <see cref="LocalHarness"/>: a value, or the refusal the protocol answers with.</summary>
/// <summary>A file kept with a memory entry: its media type and its bytes.</summary>
public sealed record MemoryFileContent(string MimeType, byte[] Bytes);

/// <summary>What a round of embedding did: how many entries it embedded, and how many still wait.</summary>
public sealed record MemoryEmbedding(int Embedded, int Waiting);

public sealed record Answer<T>(T? Value, HarnessError? Refusal)
{
    public static Answer<T> Of(T value) => new(value, null);

    public static Answer<T> Refused(HarnessError refusal) => new(default, refusal);

    public static Answer<T> Refused(string code, string? message = null, IReadOnlyList<string>? problems = null) =>
        new(default, LocalHarness.Error(code, message, problems));
}
