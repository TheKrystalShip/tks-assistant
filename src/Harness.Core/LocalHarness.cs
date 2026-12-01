using TheKrystalShip.Harness.Schedules;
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
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using BranchOutcome = TheKrystalShip.Llm.Models.BranchOutcome;
using ConversationTitle = TheKrystalShip.Llm.Models.ConversationTitle;
using TurnFeedbackRating = TheKrystalShip.Llm.Models.TurnFeedbackRating;
using PersonFactRecord = TheKrystalShip.Llm.Models.PersonFactRecord;
using TurnAttachment = TheKrystalShip.Llm.Models.TurnAttachment;

namespace TheKrystalShip.Harness;

/// <summary>What taking a message came to: the turn it started, or the turn that takes it when the inbox holds it (<paramref name="Held"/>).</summary>
public sealed record TurnStart(string TurnId, InputHeldFrame? Held);

/// <summary>
/// What a plugin does with the harness (<c>docs/harness-protocol.md</c>), called in process: register a
/// profile, start a turn, follow its frames, answer its calls and their asks, cancel it, compact a
/// conversation. Every transport goes through here: the HTTP routes, and a host that embeds the core.
/// Answers are the contract's types; a refusal is a <see cref="HarnessError"/> with the protocol's code.
/// </summary>
public sealed class LocalHarness
{
    /// <summary>The longest feedback a person may write with an answer to an ask.</summary>
    public const int MaxReplyMessage = 4000;

    /// <summary>The longest note a person may leave with a thumbs-down.</summary>
    public const int MaxFeedbackNote = 2000;

    private readonly ProfileRegistry _registry;
    private readonly ProfileWarmer _warmer;
    private readonly SpeechService _speech;
    private readonly TurnManager _turns;
    private readonly ScheduleBook _schedules;
    private readonly IAttachmentStore _attachments;
    private readonly IConversationStore _conversations;
    private readonly ILlmImageInput _images;
    private readonly TokenCalibration _calibration;
    private readonly IConversationCompactor _compactor;
    private readonly PersonEvents _events;
    private readonly IMemoryStore _memories;
    private readonly MemoryOptions _memoryLimits;
    private readonly IApprovalStore _approvals;
    private readonly IPersonStore _personStore;
    private readonly ISyncStore _sync;
    private readonly PersonKnowledge _person;
    private readonly PersonOptions _personLimits;
    private readonly HarnessOptions _options;
    private readonly bool _thinkDefault;
    private readonly ILogger<LocalHarness> _logger;

    internal LocalHarness(
        ProfileRegistry registry, ProfileWarmer warmer, SpeechService speech, TurnManager turns,
        IAttachmentStore attachments, IConversationStore conversations, ILlmImageInput images, TokenCalibration calibration,
        IConversationCompactor compactor, PersonEvents events, IMemoryStore memories, IOptions<MemoryOptions> memoryLimits,
        IApprovalStore approvals, IPersonStore personStore, ISyncStore sync, PersonKnowledge person, IOptions<PersonOptions> personLimits,
        IOptions<HarnessOptions> options, IOptions<LlmBackendOptions> backend, ScheduleBook schedules, ILogger<LocalHarness> logger)
    {
        _schedules = schedules;
        _personStore = personStore;
        _sync = sync;
        _person = person;
        _personLimits = personLimits.Value;
        _registry = registry;
        _warmer = warmer;
        _speech = speech;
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
        _logger = logger;
    }

    // ---- profiles -----------------------------------------------------------------------------

    /// <summary>Registers <paramref name="plugin"/>'s profile, warming its prompt the first time; answers its hash.</summary>
    public async Task<Answer<string>> RegisterProfileAsync(string plugin, PluginProfile profile, CancellationToken cancellationToken)
    {
        Registration registration;
        try
        {
            registration = _registry.Register(plugin, profile, await _speech.ProblemsAsync(profile, cancellationToken));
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
    internal async Task<Answer<Admittance>> AdmitAsync(string plugin, TurnRequest request, CancellationToken cancellationToken)
    {
        if (TurnProblems(request) is { Count: > 0 } problems)
            return Answer<Admittance>.Refused(HarnessErrors.BadRequest, problems: problems);

        // A message id already opened, or already answered by a turn it was steered into, is answered with that turn.
        if (_turns.FindByMessage(plugin, request.Person.Subject, request.MessageId) is { } opened)
            return Answer<Admittance>.Of(new Admittance(opened));

        if (_registry.Find(plugin, request.ProfileHash) is not { } profile)
            return Answer<Admittance>.Refused(HarnessErrors.ProfileUnknown);

        // A queued input's turn is the input's message, with the context and rules of the request that starts it.
        InboxRow? queued = null;
        if (request.InputId is { } inputId)
        {
            if (_turns.QueuedInput(plugin, inputId) is not { } input)
                return Answer<Admittance>.Refused(HarnessErrors.InputUnknown);
            queued = input.Row;
            request = input.Request with
            {
                ProfileHash = request.ProfileHash,
                Context = request.Context,
                Rules = request.Rules,
                Delivery = null,
                InputId = null,
            };
        }

        var started = await StartAsync(plugin, request, profile, queued is null, cancellationToken, queued?.Source);
        if (queued is not null && started.Value is { Held: null })
            _turns.Delivered(plugin, queued);
        return started;
    }

    private async Task<Answer<Admittance>> StartAsync(
        string plugin, TurnRequest request, RegisteredProfile profile, bool fromPerson, CancellationToken cancellationToken,
        InputSource? source = null)
    {

        // A conversation runs on one harness. This one starts no turn, and resumes or continues none, on a conversation whose
        // newest move names another; a conversation with no move yet is placed here by its first turn.
        var key = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        var home = request.Resume || request.Continue
            ? await _conversations.GetHomeAsync(plugin, key, cancellationToken)
            : await _conversations.PlaceAsync(plugin, key, Home, cancellationToken);
        if (home is not null && home != Home)
            return Answer<Admittance>.Refused(Elsewhere(home));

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

        // A turn takes input on the conversation: the message waits in its inbox, for that turn or the next. A queued
        // input's turn is the inbox delivering it, and is held no further.
        if (fromPerson && _turns.Hold(plugin, request, request.Attachments?.Count ?? 0) is { } hold)
            return HeldAnswer(request, hold);

        // A message to a conversation whose turn this harness left unfinished resumes it, the message steered in.
        if (fromPerson && request.Attachments is not { Count: > 0 } && request.Answers is not { Count: > 0 }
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

        var attached = await AttachmentAdmission.ClaimAsync(
            plugin, request, _attachments, _conversations, _images, _calibration, _options.Attachments, cancellationToken);
        if (attached.Refusal is { } refusal)
            return Answer<Admittance>.Refused(refusal);

        var admission = _turns.Admit(plugin, request, profile, attached.Value!, source: source);
        return admission.QueueFull ? Answer<Admittance>.Refused(HarnessErrors.QueueFull) : Answer<Admittance>.Of(new Admittance(admission.Turn!));
    }

    private static Answer<Admittance> HeldAnswer(TurnRequest request, HoldOutcome hold) =>
        hold.Full || hold.Row is null
            ? Answer<Admittance>.Refused(HarnessErrors.QueueFull)
            : Answer<Admittance>.Of(new Admittance(
                hold.Taking!,
                new InputHeldFrame
                {
                    InputId = hold.Row.Id,
                    Delivery = hold.Row.Delivery,
                    ConversationId = request.ConversationId,
                    TurnId = hold.Taking?.Id ?? "",
                }));

    /// <summary>
    /// Follows a turn's frames from after <paramref name="after"/>. The reader keeps the turn alive until it is
    /// disposed, as an open stream does; null for a turn that is not <paramref name="plugin"/>'s.
    /// </summary>
    public TurnReader? Follow(string plugin, string turnId, long after) =>
        _turns.Find(plugin, turnId) is { } turn ? new TurnReader(turn, after) : null;

    internal HarnessTurn? Find(string plugin, string turnId) => _turns.Find(plugin, turnId);

    /// <summary>
    /// What <paramref name="plugin"/> is to pick up here: its turns running or waiting, and the conversations this harness
    /// left with an unfinished turn and nothing running on them, oldest first (<c>GET /work</c>).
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

        var queued = new List<QueuedWork>();
        foreach (var r in _turns.Due(plugin, leftUnfinished))
            queued.Add(new QueuedWork
            {
                InputId = r.Id,
                Subject = r.Subject,
                DisplayName = r.DisplayName,
                ConversationId = r.ConversationId,
                MessageId = r.MessageId,
                ProfileHash = r.ProfileHash,
                Source = r.Source,
                Check = await _schedules.CheckOfAsync(plugin, r, cancellationToken),
            });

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

    /// <summary>The calls a turn is waiting on.</summary>
    public PendingToolCalls? Pending(string plugin, string turnId) => _turns.Find(plugin, turnId)?.Pending();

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

        return await _turns.ReplyAsync(plugin, subject, turnId, requestId, post, cancellationToken) switch
        {
            ReplyOutcome.Accepted => null,
            ReplyOutcome.Replied => Error(HarnessErrors.PermissionReplied),
            _ => Error(HarnessErrors.PermissionUnknown),
        };
    }

    // ---- conversations ------------------------------------------------------------------------

    /// <summary>The name this harness gives itself in a conversation's <c>moved</c> entries.</summary>
    public string Home => string.IsNullOrWhiteSpace(_options.Home) ? HarnessOptions.DefaultHome : _options.Home;

    /// <summary>
    /// Names this harness the home of a conversation that has none yet, as a conversation's first entries are
    /// written; one that already has a home keeps it.
    /// </summary>
    internal Task<string> PlaceAsync(string plugin, string conversationKey, CancellationToken cancellationToken) =>
        _conversations.PlaceAsync(plugin, conversationKey, Home, cancellationToken);

    /// <summary>
    /// Moves a person's conversation here: writes a <c>moved</c> entry naming this harness, so its next turn runs
    /// here and every other harness refuses one. A conversation that already runs here is answered unchanged. One
    /// this harness holds nothing of, or holds only the move that names another harness (its turns not yet synced
    /// here), is taken here all the same: the client names a conversation it knows, and its next turn here is the
    /// conversation's first on this harness. A conversation that lives elsewhere while a turn of it still runs or
    /// waits on this harness (a turn that began before the conversation moved away) is refused with
    /// <c>turn-running</c>: a move never cuts a turn off, and the caller moves it again once the turn has ended or
    /// been cancelled. A hidden conversation moves and stays hidden.
    /// </summary>
    public async Task<Answer<ConversationInfo>> MoveConversationHereAsync(
        string plugin, string subject, string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConversationInfo>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var key = ConversationKeys.Of(subject, id);
        var row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), includeDeleted: true, cancellationToken))
            .FirstOrDefault(r => r.ConversationId == key);
        if (row is null)
        {
            if (await _conversations.MoveAsync(plugin, key, Home, cancellationToken))
                _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = id, Change = ConversationChanges.Moved });
            return Answer<ConversationInfo>.Of(new ConversationInfo
            {
                Id = id,
                Title = ConversationTitle.NewConversation,
                Think = _thinkDefault,
                Home = Home,
            });
        }

        if ((row.Home ?? Home) != Home)
        {
            if (_turns.Busy(plugin, key))
                return Answer<ConversationInfo>.Refused(HarnessErrors.TurnRunning);
            if (await _conversations.MoveAsync(plugin, key, Home, cancellationToken))
                _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = id, Change = ConversationChanges.Moved });
        }

        row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), includeDeleted: true, cancellationToken))
            .First(r => r.ConversationId == key);
        return Answer<ConversationInfo>.Of(ConversationShapes.InfoOf(row, subject, _thinkDefault, Home));
    }

    /// <summary>
    /// Lists a person's conversations under the plugin, each with its home. A hidden conversation is left out unless
    /// <paramref name="includeHidden"/> is set, and then it is listed with <see cref="ConversationInfo.Hidden"/> set.
    /// </summary>
    public async Task<Answer<ConversationList>> ListConversationsAsync(
        string plugin, string subject, bool includeHidden, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConversationList>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var rows = await _conversations.ListConversationsAsync(
            plugin, ConversationKeys.ScopeOf(subject), includeDeleted: includeHidden, cancellationToken);
        return Answer<ConversationList>.Of(new ConversationList
        {
            Conversations = [.. rows.Select(r => ConversationShapes.InfoOf(r, subject, _thinkDefault, Home))],
        });
    }

    /// <summary>
    /// Reads one of a person's conversations as its history: every turn and compaction checkpoint, oldest first,
    /// with its home, its branch origin and its branches. An id with no history reads as an empty one. <paramref name="now"/>
    /// is the time the entries' ages are stated from.
    /// </summary>
    public async Task<Answer<ConversationHistory>> ReadConversationAsync(
        string plugin, string subject, string id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<ConversationHistory>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var key = ConversationKeys.Of(subject, id);
        var home = await _conversations.GetHomeAsync(plugin, key, cancellationToken);
        var entries = await _conversations.GetHistoryAsync(plugin, key, cancellationToken);
        var preferences = await _conversations.GetPreferencesAsync(plugin, key, cancellationToken);
        var origin = await _conversations.GetBranchSourceAsync(plugin, key, cancellationToken);
        var branches = await _conversations.ListBranchesAsync(plugin, key, cancellationToken);

        return Answer<ConversationHistory>.Of(new ConversationHistory
        {
            Id = id,
            Entries = [.. entries.Select(e => ConversationShapes.EntryOf(e, now, subject))],
            Think = preferences.Think ?? _thinkDefault,
            Home = home ?? Home,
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
    /// Hides a person's conversation: a <c>deleted</c> entry that takes it out of their list while every entry
    /// stays. Hiding what is hidden, or what never existed, is the state asked for.
    /// </summary>
    public async Task<HarnessError?> HideConversationAsync(string plugin, string subject, string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");
        await _conversations.SoftDeleteAsync(plugin, ConversationKeys.Of(subject, id), cancellationToken);
        _events.Publish(plugin, subject, new ConversationDeletedEvent { ConversationId = id });
        return null;
    }

    /// <summary>The refusal of a turn on a conversation that runs on <paramref name="home"/>.</summary>
    internal static HarnessError Elsewhere(string home) => new()
    {
        Error = HarnessErrors.ConversationElsewhere,
        Message = $"The conversation runs on {home}. Move it here to continue it here.",
        Home = home,
    };

    /// <summary>Folds a person's conversation's earlier turns into a summary on its profile's slot.</summary>
    public async Task<Answer<CompactionResult>> CompactAsync(
        string plugin, string subject, string conversationId, string profileHash, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<CompactionResult>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        if (string.IsNullOrWhiteSpace(profileHash))
            return Answer<CompactionResult>.Refused(HarnessErrors.BadRequest, "profileHash is required.");
        if (_registry.Find(plugin, profileHash) is not { } profile)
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

        if (outcome == BranchOutcome.Created)
            await PlaceAsync(plugin, branchKey, cancellationToken);

        var origin = await _conversations.GetBranchSourceAsync(plugin, branchKey, cancellationToken);
        var from = origin is null ? null : ConversationShapes.OriginOf(origin, subject);
        var created = outcome == BranchOutcome.Created;
        if (created)
            _events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = branchId, BranchedFrom = from });

        var row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken))
            .FirstOrDefault(r => r.ConversationId == branchKey);
        var info = row is null
            ? new ConversationInfo { Id = branchId, Title = ConversationTitle.NewConversation, Think = _thinkDefault, BranchedFrom = from, Home = Home }
            : ConversationShapes.InfoOf(row, subject, _thinkDefault, Home);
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

    // ---- attachments --------------------------------------------------------------------------

    /// <summary>Takes a file a person attaches, for a turn of theirs to name; answers what it was taken as.</summary>
    public async Task<Answer<AttachmentInfo>> UploadAttachmentAsync(
        string plugin, string subject, string? name, byte[] bytes, CancellationToken cancellationToken)
    {
        var limits = _options.Attachments;
        var (taken, refusal) = AttachmentIntake.Take(bytes, name, limits, chars => _calibration.Tokens(null, chars));
        if (taken is null)
            return Answer<AttachmentInfo>.Refused(HarnessErrors.AttachmentRefused, refusal);
        if (taken.Kind == TurnAttachment.Image && !(await _images.GetAsync(cancellationToken)).Accepted)
            return Answer<AttachmentInfo>.Refused(HarnessErrors.AttachmentRefused, "The assistant cannot read pictures.");

        // An upload no turn named is kept only for a while; sweeping when another arrives keeps it so.
        await _attachments.RemoveUnusedAsync(DateTimeOffset.UtcNow - limits.UnusedRetention, cancellationToken);
        var attachment = new TurnAttachment
        {
            Id = "a_" + Guid.NewGuid().ToString("N"),
            Kind = taken.Kind,
            Name = taken.Name,
            MimeType = taken.MimeType,
            Size = taken.Bytes.Length,
        };
        await _attachments.SaveAsync(plugin, ConversationKeys.ScopeOf(subject), attachment, taken.Bytes, cancellationToken);
        return Answer<AttachmentInfo>.Of(ConversationShapes.AttachmentInfoOf(attachment));
    }

    // ---- memory -------------------------------------------------------------------------------

    /// <summary>What the person's memory holds.</summary>
    public async Task<Answer<MemoryList>> ListMemoriesAsync(string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<MemoryList>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        var standing = await _memories.ListAsync(subject, cancellationToken);
        return Answer<MemoryList>.Of(new MemoryList { Memories = [.. standing.Select(MemoryEntryOf)] });
    }

    /// <summary>
    /// Writes a memory the person entered or corrected under <paramref name="key"/>, which a listing's key
    /// rewrites rather than duplicates. Once a person has written a memory it is theirs.
    /// </summary>
    public async Task<Answer<MemoryEntry>> WriteMemoryAsync(
        string plugin, string subject, string key, MemoryWrite write, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<MemoryEntry>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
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
        var body = write.Body?.Trim() ?? "";
        if (body.Length > _memoryLimits.MaxBodyLength)
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.BadRequest, $"That body is {body.Length} characters and the limit is {_memoryLimits.MaxBodyLength}. Keep what matters and drop the rest.");

        var record = new Llm.Models.MemoryRecord(sanitized, summary, body, DateTimeOffset.UtcNow, Origin: null, plugin);
        // A refusal is only ever a new memory past the cap; a rewrite goes through at the cap.
        if (!await _memories.WriteAsync(subject, record, cancellationToken))
            return Answer<MemoryEntry>.Refused(
                HarnessErrors.MemoryFull,
                $"This person already has {_memoryLimits.MaxPerOwner} memories, which is the limit. "
                + "Forget one that no longer matters, then write this one again.");
        return Answer<MemoryEntry>.Of(MemoryEntryOf(record));
    }

    /// <summary>Forgets a memory; forgetting what is already forgotten is the state asked for.</summary>
    public async Task<HarnessError?> ForgetMemoryAsync(string subject, string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Error(HarnessErrors.BadRequest, "The person's subject is required.");
        if (MemoryKey.Sanitize(key) is { } sanitized)
            await _memories.ForgetAsync(subject, sanitized, cancellationToken);
        return null;
    }

    internal static MemoryEntry MemoryEntryOf(Llm.Models.MemoryRecord memory) => new()
    {
        Key = memory.Key,
        Summary = memory.Summary,
        Body = memory.Body,
        WrittenAt = memory.WrittenAt,
        Source = memory.Origin is null ? "person" : "conversation",
        Plugin = memory.Plugin,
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
            record = new PersonFactRecord(field.StoreKey, null, entries.Value, DateTimeOffset.UtcNow, Origin: null, plugin);
        }
        else
        {
            var value = PersonValues.Value(field.Field, write.Value, _personLimits);
            if (value.IsFailure)
                return Answer<PersonFact>.Refused(HarnessErrors.BadRequest, value.Error);
            record = new PersonFactRecord(field.StoreKey, value.Value, null, DateTimeOffset.UtcNow, Origin: null, plugin);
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

    /// <summary>The rules a person's turns run under: the profile's, and what the person approved with <c>always</c>.</summary>
    public async Task<PermissionList> ListApprovalsAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        var saved = await _approvals.ListAsync(plugin, subject, cancellationToken);
        return new PermissionList
        {
            Rules = _registry.Current(plugin)?.Profile.Permissions ?? [],
            Approvals =
            [
                .. saved.Select(a => new SavedApproval
                {
                    Id = a.Id, Permission = a.Permission, Pattern = a.Pattern, Title = a.Title, CreatedAt = a.CreatedAt,
                }),
            ],
        };
    }

    /// <summary>Withdraws one of the person's saved approvals.</summary>
    public async Task<HarnessError?> RemoveApprovalAsync(string plugin, string subject, string id, CancellationToken cancellationToken) =>
        await _approvals.RemoveAsync(plugin, subject, id, cancellationToken) ? null : Error(HarnessErrors.NotFound);

    // ---- schedules ----------------------------------------------------------------------------

    /// <summary>A person's conversation's schedules, removed ones included, in the order they were made.</summary>
    public async Task<ScheduleList> ConversationSchedulesAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        new() { Schedules = await _schedules.OfAsync(plugin, subject, conversationId, cancellationToken) };

    /// <summary>Every schedule of the person's conversations under the plugin that still stands, soonest first.</summary>
    public async Task<ScheduleList> SchedulesAsync(string plugin, string subject, CancellationToken cancellationToken) =>
        new() { Schedules = await _schedules.StandingAsync(plugin, subject, cancellationToken) };

    /// <summary>The person removes one of a conversation's schedules; <c>404</c> when it holds no standing one of that id.</summary>
    public async Task<HarnessError?> RemoveScheduleAsync(
        string plugin, string subject, string conversationId, string scheduleId, CancellationToken cancellationToken) =>
        await _schedules.RemoveAsync(plugin, subject, conversationId, scheduleId, "person", cancellationToken) is null
            ? Error(HarnessErrors.NotFound)
            : null;

    /// <summary>
    /// Takes what a wake's check answered and says whether the plugin starts its turn; <c>409 input-unknown</c> when the
    /// inbox no longer holds the wake.
    /// </summary>
    public async Task<Answer<WorkCheckAnswer>> CheckWorkAsync(string plugin, string inputId, WorkCheckPost post, CancellationToken cancellationToken) =>
        await _schedules.CheckedAsync(plugin, inputId, post, cancellationToken) is { } answer
            ? Answer<WorkCheckAnswer>.Of(answer)
            : Answer<WorkCheckAnswer>.Refused(HarnessErrors.InputUnknown);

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
        _events.Publish(plugin, subject, new ConversationRulesEvent { ConversationId = conversationId, Rules = rules.Rules });
        if (post.Allowed)
            await _turns.SettleAllowedAsync(plugin, subject, cancellationToken);
        return Answer<ConversationRuleList>.Of(rules);
    }

    // What a conversation of the plugin offers to allow: every default that asks and has a title, once per permission,
    // then every ask.
    private IEnumerable<(string Permission, string Title)> Offered(string plugin) =>
        (ProfileOf(plugin).Permissions ?? [])
            .Where(r => r.Action == PermissionActions.Ask && !string.IsNullOrWhiteSpace(r.Title))
            .Select(r => (r.Permission, Title: r.Title!.Trim()))
            .DistinctBy(r => r.Permission, StringComparer.Ordinal)
            .Append((ConversationRules.EveryAsk, ""));

    // ---- sync ---------------------------------------------------------------------------------

    /// <summary>The most entries a page of a sync read holds.</summary>
    public const int MaxSyncPage = 1000;

    /// <summary>The entries of a sync read when the caller names no limit.</summary>
    public const int DefaultSyncPage = 200;

    /// <summary>
    /// The person's conversations of <paramref name="plugin"/> after <paramref name="after"/>, with the attachments
    /// their turns name. A conversation that names no home is first given this harness's, so the side that reads
    /// the entries is the side that sends them as its own.
    /// </summary>
    public async Task<Answer<ConversationSyncPage>> PullConversationsAsync(
        string plugin, string subject, long after, int? limit, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, after) is { } refusal)
            return Answer<ConversationSyncPage>.Refused(refusal.Error, refusal.Message);

        var scope = ConversationKeys.ScopeOf(subject);
        await _sync.StampAsync(plugin, scope, Home, cancellationToken);
        var page = await _sync.ReadConversationsAsync(plugin, scope, after, PageOf(limit), cancellationToken);
        return Answer<ConversationSyncPage>.Of(new ConversationSyncPage
        {
            Entries = [.. page.Entries.Select(e => new ConversationSyncEntry
            {
                Hash = e.Hash, Row = e.Row, Conversation = e.Conversation, Kind = e.Kind, CreatedAt = e.CreatedAt,
                Payload = e.Payload, ReplayFrom = e.ReplayFrom,
            })],
            Attachments = [.. page.Attachments.Select(a => new AttachmentSyncEntry
            {
                Hash = a.Hash, Conversation = a.Conversation, Id = a.Id, Kind = a.Kind, Name = a.Name, MimeType = a.MimeType,
                Size = a.Size, CreatedAt = a.CreatedAt, Bytes = a.Bytes,
            })],
            Next = page.Next,
            More = page.More,
        });
    }

    /// <summary>Writes the conversation entries and attachments the person's conversations of <paramref name="plugin"/> lack.</summary>
    public async Task<Answer<SyncWriteResult>> PushConversationsAsync(
        string plugin, string subject, ConversationSyncPush push, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, 0) is { } refusal)
            return Answer<SyncWriteResult>.Refused(refusal.Error, refusal.Message);

        var written = await _sync.WriteConversationsAsync(
            plugin, ConversationKeys.ScopeOf(subject),
            [.. push.Entries.Select(e => new Llm.Models.SyncConversationEntry(
                e.Hash, e.Row, e.Conversation, e.Kind, e.CreatedAt, e.Payload, e.ReplayFrom))],
            [.. push.Attachments.Select(a => new Llm.Models.SyncAttachment(
                a.Hash, a.Conversation, a.Id, a.Kind, a.Name, a.MimeType, a.Size, a.CreatedAt, a.Bytes))],
            cancellationToken);
        return Answer<SyncWriteResult>.Of(ResultOf(written));
    }

    /// <summary>The person's memory after <paramref name="after"/>, whichever plugin wrote each line.</summary>
    public async Task<Answer<KeyedSyncPage>> PullMemoryAsync(string subject, long after, int? limit, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, after) is { } refusal)
            return Answer<KeyedSyncPage>.Refused(refusal.Error, refusal.Message);
        return Answer<KeyedSyncPage>.Of(PageOf(await _sync.ReadMemoryAsync(subject, after, PageOf(limit), cancellationToken)));
    }

    public async Task<Answer<SyncWriteResult>> PushMemoryAsync(string subject, KeyedSyncPush push, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, 0) is { } refusal)
            return Answer<SyncWriteResult>.Refused(refusal.Error, refusal.Message);
        return Answer<SyncWriteResult>.Of(ResultOf(await _sync.WriteMemoryAsync(subject, EntriesOf(push), cancellationToken)));
    }

    /// <summary>
    /// The person's profile after <paramref name="after"/>: the base fields that stay off no device, and
    /// <paramref name="plugin"/>'s own fields.
    /// </summary>
    public async Task<Answer<KeyedSyncPage>> PullProfileAsync(string plugin, string subject, long after, int? limit, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, after) is { } refusal)
            return Answer<KeyedSyncPage>.Refused(refusal.Error, refusal.Message);
        return Answer<KeyedSyncPage>.Of(PageOf(await _sync.ReadProfileAsync(
            subject, key => PersonFieldCatalog.Syncs(plugin, key), after, PageOf(limit), cancellationToken)));
    }

    public async Task<Answer<SyncWriteResult>> PushProfileAsync(string plugin, string subject, KeyedSyncPush push, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, 0) is { } refusal)
            return Answer<SyncWriteResult>.Refused(refusal.Error, refusal.Message);
        return Answer<SyncWriteResult>.Of(ResultOf(await _sync.WriteProfileAsync(
            subject, key => PersonFieldCatalog.Syncs(plugin, key), EntriesOf(push), cancellationToken)));
    }

    /// <summary>The person's saved approvals under <paramref name="plugin"/>, granted and removed, after <paramref name="after"/>.</summary>
    public async Task<Answer<ApprovalSyncPage>> PullApprovalsAsync(string plugin, string subject, long after, int? limit, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, after) is { } refusal)
            return Answer<ApprovalSyncPage>.Refused(refusal.Error, refusal.Message);

        var page = await _sync.ReadApprovalsAsync(plugin, subject, after, PageOf(limit), cancellationToken);
        return Answer<ApprovalSyncPage>.Of(new ApprovalSyncPage
        {
            Entries = [.. page.Entries.Select(e => new ApprovalSyncEntry
            {
                Hash = e.Hash, Row = e.Row, Permission = e.Permission, Pattern = e.Pattern, Kind = e.Kind, Title = e.Title, CreatedAt = e.CreatedAt,
            })],
            Next = page.Next,
            More = page.More,
        });
    }

    public async Task<Answer<SyncWriteResult>> PushApprovalsAsync(string plugin, string subject, ApprovalSyncPush push, CancellationToken cancellationToken)
    {
        if (SyncRefusal(subject, 0) is { } refusal)
            return Answer<SyncWriteResult>.Refused(refusal.Error, refusal.Message);
        return Answer<SyncWriteResult>.Of(ResultOf(await _sync.WriteApprovalsAsync(
            plugin, subject,
            [.. push.Entries.Select(e => new Llm.Models.SyncApprovalEntry(e.Hash, e.Row, e.Permission, e.Pattern, e.Kind, e.Title, e.CreatedAt))],
            cancellationToken)));
    }

    private static HarnessError? SyncRefusal(string subject, long after) =>
        string.IsNullOrWhiteSpace(subject) ? Error(HarnessErrors.BadRequest, "The person's subject is required.")
        : after < 0 ? Error(HarnessErrors.BadRequest, "The cursor is a row id and is not negative.")
        : null;

    private static int PageOf(int? limit) => Math.Clamp(limit ?? DefaultSyncPage, 1, MaxSyncPage);

    private static KeyedSyncPage PageOf(Llm.Models.SyncKeyedPage page) => new()
    {
        Entries = [.. page.Entries.Select(e => new KeyedSyncEntry
        {
            Hash = e.Hash, Row = e.Row, Plugin = e.Plugin, Key = e.Key, Kind = e.Kind, CreatedAt = e.CreatedAt, Payload = e.Payload,
        })],
        Next = page.Next,
        More = page.More,
    };

    private static IReadOnlyList<Llm.Models.SyncKeyedEntry> EntriesOf(KeyedSyncPush push) =>
        [.. push.Entries.Select(e => new Llm.Models.SyncKeyedEntry(e.Hash, e.Row, e.Plugin, e.Key, e.Kind, e.CreatedAt, e.Payload))];

    private static SyncWriteResult ResultOf(Llm.Models.SyncWritten written) => new()
    {
        Added = written.Added, Held = written.Held, Rejected = written.Rejected, Missing = written.Missing, Invalid = written.Invalid,
    };

    // ---- checks -------------------------------------------------------------------------------

    private static List<string> TurnProblems(TurnRequest request)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(request.MessageId) || request.MessageId.Length > 200)
            problems.Add("messageId is required and at most 200 characters");
        if (string.IsNullOrWhiteSpace(request.ProfileHash))
            problems.Add("profileHash is required");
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
        if (request.Rules is { Count: > 500 })
            problems.Add("rules: at most 500");
        problems.AddRange(PermissionRules.Problems("rules", request.Rules));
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
public sealed record Answer<T>(T? Value, HarnessError? Refusal)
{
    public static Answer<T> Of(T value) => new(value, null);

    public static Answer<T> Refused(HarnessError refusal) => new(default, refusal);

    public static Answer<T> Refused(string code, string? message = null, IReadOnlyList<string>? problems = null) =>
        new(default, LocalHarness.Error(code, message, problems));
}

/// <summary>
/// A reader of one turn's frames, each as its event name, its position and its JSON. While it is open the turn
/// counts it as a person's surface following it, as it counts an open stream.
/// </summary>
public sealed class TurnReader : IDisposable
{
    private readonly IFrameLog _log;
    private readonly IDisposable _listener;
    private long _cursor;

    internal TurnReader(IFrameLog log, long after)
    {
        _log = log;
        _listener = log.Attach();
        _cursor = after;
    }

    /// <summary>
    /// The frames after the last read; when there are none yet, waits up to <paramref name="wait"/> for one. A
    /// gap in the log (frames dropped past its bound) is a <c>log.gap</c> frame first.
    /// </summary>
    public async Task<TurnFrames> NextAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var read = _log.Read(_cursor);
        if (read.Frames.Count == 0 && read.GapFirstSeq is null && !read.Finished && wait > TimeSpan.Zero)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(read.Changed, Task.Delay(wait, waiting.Token));
            await waiting.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            read = _log.Read(_cursor);
        }

        var frames = new List<TurnFrame>(read.Frames.Count + 1);
        if (read.GapFirstSeq is { } first)
        {
            var gap = new LogGapFrame { Seq = first - 1, FirstSeq = first };
            frames.Add(new TurnFrame(gap.Seq, gap.Type, System.Text.Json.JsonSerializer.Serialize(gap, AgentContractsJsonContext.Default.LogGapFrame)));
            _cursor = Math.Max(_cursor, first - 1);
        }

        foreach (var frame in read.Frames)
        {
            frames.Add(new TurnFrame(frame.Seq, frame.Event, frame.Json));
            _cursor = frame.Seq;
        }

        // A read holds every frame after the cursor, so a turn that had ended when it was read has nothing more.
        return new TurnFrames(frames, read.Finished);
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>One frame of a turn: its event name (the frame's <c>type</c>), its position and its JSON.</summary>
public sealed record TurnFrame(long Seq, string Event, string Json);

/// <summary>What one read of a turn found; <see cref="Finished"/> when the turn has ended and nothing more will come.</summary>
public sealed record TurnFrames(IReadOnlyList<TurnFrame> Frames, bool Finished);
