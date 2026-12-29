using System.Collections.Concurrent;
using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Events;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Turns;

/// <summary>What asking for a turn came to.</summary>
/// <param name="Turn">The turn, new or the one the message id had already opened; null when refused.</param>
/// <param name="Created">Whether this request started the turn.</param>
/// <param name="QueueFull">Whether the turn was refused because too many already wait on its conversation.</param>
/// <param name="Busy">Whether a resume was refused because a turn already runs or waits on its conversation.</param>
/// <param name="Gone">Whether the turn was refused because the inbox no longer holds every input it was to start on as it was read.</param>
/// <summary>
/// What taking a message came to: the turn it started, or, when its conversation's inbox holds it (<see cref="Held"/>),
/// the turn that takes input there.
/// </summary>
internal sealed record Admittance(HarnessTurn Turn, HeldInput? Held = null);

/// <summary>What holding a message in its conversation's inbox came to.</summary>
/// <param name="Row">The row that holds it, new or the one its message id already named; null when the inbox is full.</param>
/// <param name="Taking">The turn that takes input on the conversation, which a steer is delivered into.</param>
/// <param name="Full">Whether the inbox holds as many inputs as it may.</param>
internal sealed record HoldOutcome(InboxRow? Row, HarnessTurn? Taking, bool Full);

internal readonly record struct Admission(HarnessTurn? Turn, bool Created, bool QueueFull, bool Busy = false, bool Gone = false);

/// <summary>
/// The turns of every plugin: admitting them, running them and keeping their logs for a while after.
/// </summary>
/// <remarks>
/// <para>
/// <b>A message id opens one turn per person.</b> Asking again with the id of a turn of that person still held answers with that
/// turn. The ids are held as long as the turn's log, <see cref="HarnessOptions.LogRetention"/> after the
/// turn ends.
/// </para>
/// <para>
/// <b>A conversation runs one turn at a time.</b> The model answers into a single history, and two turns
/// against it would each read a context the other has not written yet. A turn behind another waits, up
/// to <see cref="HarnessOptions.MaxQueuedTurnsPerConversation"/> of them; past that a new turn is refused.
/// </para>
/// <para>
/// A turn runs on its own to its end, whether or not anybody reads its stream; it is cancelled when asked to be, or when the
/// harness stops.
/// </para>
/// </remarks>
internal sealed class TurnManager : IDisposable
{
    private readonly HarnessOptions _options;
    private readonly LlmAgentOptions _agentOptions;
    private readonly ITurnRunner _runner;
    private readonly IConversationStore _store;
    private readonly TurnReminder _reminder;
    private readonly TurnZone _zone;
    private readonly LlmBackendOptions _backend;
    private readonly IMemoryStore _memories;
    private readonly MemoryOptions _memoryOptions;
    private readonly IPersonStore _personStore;
    private readonly PersonKnowledge _person;
    private readonly PersonOptions _personLimits;
    private readonly PageFetcher _fetcher;
    private readonly WebSearchClient _search;
    private readonly UsageLedger _usage;
    private readonly PersonEvents _events;
    private readonly SpeechService _speech;
    private readonly ImageService _images;
    private readonly PictureReading _imageInput;
    private readonly PageBook? _pages;
    private readonly MemoryReading? _reading;
    private readonly IApprovalStore _approvals;
    private readonly InboxStore _inbox;
    private readonly NoticeBook _notices;
    private readonly TimeProvider _clock;
    private readonly ILogger<TurnManager> _logger;
    private readonly ILogger<HarnessTurn> _turnLogger;
    private readonly IAgentTools? _agents;
    private readonly IAttachmentStore? _attachments;
    private readonly MemoryReview? _review;
    private readonly WayReview? _ways;
    private readonly OutdatedLines? _outdated;
    private readonly Hooks.HookBook? _hooks;
    private readonly IBackendPresence _presence;
    private readonly PastSearch? _past;
    private readonly ModelProfileSource _models;

    private readonly Lock _admit = new();
    private readonly ConcurrentDictionary<string, HarnessTurn> _byId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HarnessTurn> _byMessage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();

    // Where a turn reads its agent's cut, which the definition registered last gives whatever profile the turn runs under.
    private readonly Profiles.ProfileRegistry? _profiles;

    public TurnManager(
        IOptions<HarnessOptions> options,
        IOptions<LlmAgentOptions> agentOptions,
        ITurnRunner runner,
        IConversationStore store,
        TurnReminder reminder,
        TurnZone zone,
        IOptions<LlmBackendOptions> backend,
        IMemoryStore memories,
        IOptions<MemoryOptions> memoryOptions,
        IPersonStore personStore,
        PersonKnowledge person,
        IOptions<PersonOptions> personLimits,
        PageFetcher fetcher,
        WebSearchClient search,
        UsageLedger usage,
        PersonEvents events,
        SpeechService speech,
        ImageService images,
        PictureReading imageInput,
        IApprovalStore approvals,
        InboxStore inbox,
        NoticeBook notices,
        TimeProvider clock,
        ILogger<TurnManager> logger,
        ILogger<HarnessTurn> turnLogger,
        IAgentTools? agents = null,
        MemoryReview? review = null,
        WayReview? ways = null,
        OutdatedLines? outdated = null,
        IAttachmentStore? attachments = null,
        Profiles.ProfileRegistry? profiles = null,
        Hooks.HookBook? hooks = null,
        IBackendPresence? presence = null,
        PageBook? pages = null,
        MemoryReading? reading = null,
        PastSearch? past = null,
        ModelProfileSource? models = null)
    {
        _models = models ?? ModelProfileSource.Generic();
        _past = past;
        _pages = pages;
        _reading = reading;
        _presence = presence ?? AlwaysPresent.Instance;
        _hooks = hooks;
        _profiles = profiles;
        _attachments = attachments;
        _review = review;
        _ways = ways;
        _outdated = outdated;
        _agents = agents;
        _approvals = approvals;
        _inbox = inbox;
        _notices = notices;
        _clock = clock;
        _speech = speech;
        _images = images;
        _imageInput = imageInput;
        _events = events;
        _options = options.Value;
        _agentOptions = agentOptions.Value;
        _runner = runner;
        _store = store;
        _reminder = reminder;
        _zone = zone;
        _backend = backend.Value;
        _memories = memories;
        _memoryOptions = memoryOptions.Value;
        _personStore = personStore;
        _person = person;
        _personLimits = personLimits.Value;
        _fetcher = fetcher;
        _search = search;
        _usage = usage;
        _logger = logger;
        _turnLogger = turnLogger;
    }

    /// <summary>One conversation's running turn and the ones waiting behind it.</summary>
    private sealed class Lane
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Count;

        /// <summary>The ids of the turns running or waiting, in the order they were opened. Guarded by the manager's admit lock.</summary>
        public readonly List<string> Order = [];
    }

    /// <summary>Every turn of <paramref name="plugin"/> that has not ended, oldest first.</summary>
    public IReadOnlyList<HarnessTurn> OpenTurns(string plugin) =>
    [
        .. _byId.Values
            .Where(t => !t.Finished && string.Equals(t.Plugin, plugin, StringComparison.Ordinal))
            .OrderBy(t => t.StartedAt),
    ];

    /// <summary>The person's turns of <paramref name="plugin"/> that have not ended, oldest first.</summary>
    public IReadOnlyList<HarnessTurn> OpenTurnsOf(string plugin, string subject) =>
    [
        .. _byId.Values
            .Where(t => !t.Finished && string.Equals(t.Plugin, plugin, StringComparison.Ordinal)
                        && string.Equals(t.Request.Person.Subject, subject, StringComparison.Ordinal))
            .OrderBy(t => t.StartedAt),
    ];

    /// <summary>The turn of the person's conversation that is running, or null.</summary>
    internal HarnessTurn? RunningOn(string plugin, string subject, string conversationId) =>
        OpenTurnsOf(plugin, subject).FirstOrDefault(t => t.Running && t.Request.ConversationId == conversationId);

    /// <summary>The oldest ask of the person's conversation that waits on them, with the turn it waits in; null when none does.</summary>
    internal (HarnessTurn Turn, PermissionRequest Ask)? WaitingAsk(string plugin, string subject, string conversationId)
    {
        foreach (var turn in OpenTurnsOf(plugin, subject).Where(t => t.Request.ConversationId == conversationId))
            if (turn.WaitingAsks().FirstOrDefault() is { } ask)
                return (turn, ask);
        return null;
    }

    /// <summary>The newest turn of the person's conversation whose log is still held, ended or not; null when none is.</summary>
    internal HarnessTurn? LatestOn(string plugin, string subject, string conversationId) =>
        _byId.Values
            .Where(t => string.Equals(t.Plugin, plugin, StringComparison.Ordinal) && t.Request.Person.Subject == subject
                        && t.Request.ConversationId == conversationId)
            .OrderByDescending(t => t.StartedAt)
            .FirstOrDefault();

    /// <summary>The turn <paramref name="plugin"/> opened for <paramref name="subject"/> with <paramref name="messageId"/>, if its log is still held.</summary>
    public HarnessTurn? FindByMessage(string plugin, string subject, string messageId) =>
        _byMessage.GetValueOrDefault(MessageKey(plugin, subject, messageId));

    /// <summary>The turn <paramref name="turnId"/> of <paramref name="plugin"/>; a turn of another plugin is not found.</summary>
    public HarnessTurn? Find(string plugin, string turnId) =>
        _byId.TryGetValue(turnId, out var turn) && string.Equals(turn.Plugin, plugin, StringComparison.Ordinal)
            ? turn
            : null;

    /// <summary>Whether a turn of <paramref name="plugin"/> is running or waiting on <paramref name="conversationKey"/>.</summary>
    public bool Busy(string plugin, string conversationKey)
    {
        lock (_admit)
            return _lanes.TryGetValue($"{plugin}\n{conversationKey}", out var lane) && lane.Count > 0;
    }

    /// <summary>
    /// Opens a turn, or answers with the one the message id already opened. A turn that starts on inputs of its conversation's
    /// inbox takes them out as it is opened, every one of <paramref name="taking"/> or none, so none is told twice and none is
    /// removed that no turn tells.
    /// </summary>
    public Admission Admit(
        string plugin, TurnRequest request, RegisteredProfile profile, IReadOnlyList<StoredAttachment>? attachments = null,
        string? resumedPrompt = null, InputSource? source = null, ProvisionalGate? provisional = null,
        IReadOnlyList<InboxRow>? taking = null)
    {
        HarnessTurn turn;
        Lane lane;
        lock (_admit)
        {
            if (_byMessage.TryGetValue(MessageKey(plugin, request.Person.Subject, request.MessageId), out var existing))
                return new Admission(existing, false, false);

            var laneKey = $"{plugin}\n{ConversationKeys.Of(request.Person.Subject, request.ConversationId)}";
            if (!_lanes.TryGetValue(laneKey, out lane!))
                _lanes[laneKey] = lane = new Lane();
            // A resume continues a turn nothing else is running: a turn on the conversation holds its steps too.
            if ((request.Resume || request.Continue) && lane.Count > 0)
                return new Admission(null, false, false, Busy: true);
            var full = lane.Count > Math.Max(0, _options.MaxQueuedTurnsPerConversation);
            if (full || taking is { Count: > 0 } && !_inbox.Take(plugin, taking))
            {
                if (lane.Count == 0)
                    _lanes.Remove(laneKey);
                return new Admission(null, false, full, Gone: !full);
            }

            lane.Count++;
            var subject = request.Person.Subject;
            HarnessTurn? created = null;
            turn = created = new HarnessTurn("t_" + Guid.NewGuid().ToString("N"), plugin, request, profile, _options, _turnLogger, _clock)
            {
                PersonFollows = () => _events.Followed(plugin, subject),
                AsksHost = (asking, call) => HostAsked?.Invoke(asking, call),
                ClosingInput = () => CloseInput(created!),
                Attachments = attachments ?? [],
                QueuedBehind = lane.Order.Count > 0 ? lane.Order[^1] : null,
                Ahead = lane.Order.Count,
                Source = source,
                Attended = source is null || source.Attended == true,
                FromWork = source?.Kind == InputSources.Work,
                AnswersMessage = request.MessageId,
                Provisional = provisional,
            };
            lane.Order.Add(turn.Id);
            _byId[turn.Id] = turn;
            _byMessage[MessageKey(plugin, request.Person.Subject, request.MessageId)] = turn;
            // The message id of every input it starts on names the turn, as a steer's does.
            foreach (var taken in taking ?? [])
                _byMessage[MessageKey(plugin, taken.Subject, taken.MessageId)] = turn;
        }

        // A message the person sent is the person in the conversation: what it owed them there they have seen.
        if (source is null)
            _notices.Opened(plugin, request.Person.Subject, request.ConversationId);

        // Told before the run starts, so the log opens with it whenever it is read.
        turn.Publish(new TurnAdmitted(!turn.Attended, turn.Source));
        _events.Publish(plugin, request.Person.Subject, new TurnStartedEvent
        {
            ConversationId = request.ConversationId,
            TurnId = turn.Id,
            Prompt = resumedPrompt ?? AnswerText.Of(request.Prompt, request.Answers),
            StartedBy = request.Person.DisplayName,
            StartedAt = turn.StartedAt,
            QueuedBehind = turn.QueuedBehind,
            Unattended = turn.Attended ? null : true,
            Source = turn.Source,
        });
        if (taking is { Count: > 0 })
            lock (_admit)
                InboxChanged(plugin, request.Person.Subject, request.ConversationId, turn.ConversationKey);
        Subagents?.Notify(plugin, turn.ConversationKey);
        var run = Task.Run(() => RunAsync(turn, lane));
        _runOf[turn.Id] = run;
        Track(run);
        return new Admission(turn, true, false);
    }

    // ---- the inbox ----------------------------------------------------------------------------

    /// <summary>
    /// Holds a message in its conversation's inbox when a turn there takes input, as OpenCode's session holds input while
    /// it runs; null when none does, and the message starts its own turn. <paramref name="steer"/> holds it as a steer for a
    /// turn about to start (a resume it is delivered into).
    /// </summary>
    public HoldOutcome? Hold(string plugin, TurnRequest request, int attachments, bool steer = false)
    {
        var key = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        lock (_admit)
        {
            var taking = TakingInput(plugin, key);
            if (taking is null && !steer)
                return null;

            // A steer is text: what comes with files or answers is a message of its own.
            var delivery = steer ? InputDeliveries.Steer
                : attachments > 0 || request.Answers is { Count: > 0 } ? InputDeliveries.Queue
                : request.Delivery ?? InputDeliveries.Queue;
            // The bound is on what the person sends: reports and wakes that wait there take none of their room.
            if (_inbox.Of(plugin, key).Count(r => r.Source is null) > Math.Max(0, _options.MaxQueuedTurnsPerConversation))
                return new HoldOutcome(null, taking, Full: true);

            var stored = request with { Delivery = null, InputId = null };
            var (row, added) = _inbox.Add(new InboxRow
            {
                Id = "in_" + Guid.NewGuid().ToString("N"),
                Plugin = plugin,
                Subject = request.Person.Subject,
                ConversationKey = key,
                ConversationId = request.ConversationId,
                MessageId = request.MessageId,
                Delivery = delivery,
                Text = AnswerText.Of(request.Prompt, request.Answers),
                DisplayName = request.Person.DisplayName,
                ProfileHash = request.ProfileHash,
                Attachments = attachments,
                Request = JsonSerializer.Serialize(stored, AgentContractsJsonContext.Default.TurnRequest),
                CreatedAt = _clock.GetUtcNow(),
            });
            if (added)
            {
                _notices.Opened(plugin, request.Person.Subject, request.ConversationId);
                InboxChanged(plugin, request.Person.Subject, request.ConversationId, key);
            }

            return new HoldOutcome(row, taking, Full: false);
        }
    }

    /// <summary>
    /// Puts a monitor's wake in its conversation's inbox, queued, whether or not a turn runs there: the agent's turn runs
    /// unattended on it. <paramref name="text"/> is what the model reads, with what the monitor read quoted as data. The
    /// message id names the wake, so one is held once, and says what the latest call gave it.
    /// </summary>
    internal void HoldMonitorWake(
        string plugin, string profileHash, MonitorRecord monitor, string messageId, string text, int? times = null, int? unread = null)
    {
        if (RewriteWake(plugin, monitor.Subject, monitor.ConversationId, messageId, text, times, unread))
            return;

        var key = ConversationKeys.Of(monitor.Subject, monitor.ConversationId);
        var request = new TurnRequest
        {
            MessageId = messageId,
            ProfileHash = profileHash,
            ConversationId = monitor.ConversationId,
            Person = new TurnPerson { Subject = monitor.Subject, DisplayName = monitor.DisplayName },
            Prompt = text,
            TimeZone = monitor.Zone,
        };
        lock (_admit)
        {
            var (_, added) = _inbox.Add(new InboxRow
            {
                Id = "in_" + Guid.NewGuid().ToString("N"),
                Plugin = plugin,
                Subject = monitor.Subject,
                ConversationKey = key,
                ConversationId = monitor.ConversationId,
                MessageId = messageId,
                Delivery = InputDeliveries.Queue,
                Text = text,
                DisplayName = monitor.DisplayName,
                ProfileHash = profileHash,
                Attachments = 0,
                Request = JsonSerializer.Serialize(request, AgentContractsJsonContext.Default.TurnRequest),
                CreatedAt = _clock.GetUtcNow(),
                Source = new InputSource { Kind = InputSources.Monitor, Id = monitor.Id, Title = monitor.Description, Times = times, Unread = unread, AskedAt = monitor.AskedAt },
            });
            if (added)
                InboxChanged(plugin, monitor.Subject, monitor.ConversationId, key);
        }

        WorkChanged?.Invoke(plugin);
    }

    /// <summary>
    /// Changes what a monitor's wake says while it waits in its conversation's inbox, so that it tells more; false when it no longer
    /// waits. A turn that is starting on the wake as it was starts on it as it is.
    /// </summary>
    internal bool RewriteWake(
        string plugin, string subject, string conversationId, string messageId, string text, int? times = null, int? unread = null)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        lock (_admit)
        {
            if (_inbox.Of(plugin, key).FirstOrDefault(r => r.MessageId == messageId) is not { } row
                || JsonSerializer.Deserialize(row.Request, AgentContractsJsonContext.Default.TurnRequest) is not { } request
                || !_inbox.Rewrite(
                    plugin, row.Id, text, JsonSerializer.Serialize(request with { Prompt = text }, AgentContractsJsonContext.Default.TurnRequest),
                    row.Source! with { Times = times, Unread = unread }))
                return false;
            InboxChanged(plugin, subject, conversationId, key);
        }

        WorkChanged?.Invoke(plugin);
        return true;
    }

    /// <summary>
    /// Puts an input no person wrote in a conversation's inbox: a sub-agent's task or follow-up, the report that wakes its
    /// parent, or a background command's. It is queued, whether or not a turn runs there, unless <paramref name="joinsRun"/> and a turn
    /// of the conversation takes input, which steers it into that run. The message id names the input, so one is held once.
    /// </summary>
    internal void HoldInput(
        string plugin, string subject, string displayName, string zone, string conversationId, string messageId, string text,
        InputSource source, string profileHash, bool joinsRun)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        var request = new TurnRequest
        {
            MessageId = messageId,
            ProfileHash = profileHash,
            ConversationId = conversationId,
            Person = new TurnPerson { Subject = subject, DisplayName = displayName },
            Prompt = text,
            TimeZone = zone,
        };
        lock (_admit)
        {
            var (_, added) = _inbox.Add(new InboxRow
            {
                Id = "in_" + Guid.NewGuid().ToString("N"),
                Plugin = plugin,
                Subject = subject,
                ConversationKey = key,
                ConversationId = conversationId,
                MessageId = messageId,
                Delivery = joinsRun && TakingInput(plugin, key) is not null ? InputDeliveries.Steer : InputDeliveries.Queue,
                Text = text,
                DisplayName = displayName,
                ProfileHash = profileHash,
                Attachments = 0,
                Request = JsonSerializer.Serialize(request, AgentContractsJsonContext.Default.TurnRequest),
                CreatedAt = _clock.GetUtcNow(),
                Source = source,
            });
            if (added)
                InboxChanged(plugin, subject, conversationId, key);
        }

        if (source.Kind == InputSources.SubagentReport)
            ReportHeld?.Invoke();
        WorkChanged?.Invoke(plugin);
    }

    /// <summary>Whether the conversation's inbox holds a wake for followed work already.</summary>
    internal bool HoldsWorkWake(string plugin, string subject, string conversationId) =>
        _inbox.Of(plugin, ConversationKeys.Of(subject, conversationId)).Any(r => r.Source?.Kind == InputSources.Work);

    /// <summary>
    /// Whether an input waits for the model to come back: nobody started it, and what answers is not ready, as a model that has lent the graphics card is not. What a
    /// person started brings the model back at once.
    /// </summary>
    internal bool WaitsForModel(InboxRow row) => row.Source is { Attended: not true } && !_runner.Ready;

    /// <summary>Removes every input a conversation's inbox holds, delivered to nobody.</summary>
    internal void ClearInbox(string plugin, string subject, string conversationId)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        lock (_admit)
        {
            var rows = _inbox.Of(plugin, key);
            foreach (var row in rows)
                _inbox.Remove(plugin, row.Id);
            if (rows.Count > 0)
                InboxChanged(plugin, subject, conversationId, key);
        }
    }

    /// <summary>
    /// Whether the conversation's inbox holds an input, or a turn of it runs or waits. In that order: an input leaves the inbox as
    /// its turn opens, so one that is no longer there is seen as the turn.
    /// </summary>
    internal bool Occupied(string plugin, string conversationKey) =>
        _inbox.Of(plugin, conversationKey).Count > 0 || Busy(plugin, conversationKey);

    /// <summary>The inbox of a person's conversation, oldest first.</summary>
    public IReadOnlyList<PendingInput> InboxOf(string plugin, string subject, string conversationId) =>
        [.. _inbox.Of(plugin, ConversationKeys.Of(subject, conversationId)).Select(PendingOf)];

    /// <summary>
    /// Changes an input of a person's conversation between steer and queue; false when the inbox no longer holds it. A
    /// sub-agent's report stays as it is: a steer is the person's own words.
    /// </summary>
    public bool ChangeInput(string plugin, string subject, string conversationId, string inputId, string delivery)
    {
        lock (_admit)
        {
            if (_inbox.Get(plugin, inputId) is not { } row || row.Subject != subject || row.ConversationId != conversationId)
                return false;
            // A queued message that carries files or answers stays queued: a steer is text.
            if (delivery == InputDeliveries.Steer && (row.Attachments > 0 || row.Text != PromptOf(row) || WaitingReports.IsSubagents(row)))
                return true;
            if (row.Delivery == delivery || !_inbox.SetDelivery(plugin, inputId, delivery))
                return row.Delivery == delivery;

            // A steer for a turn that no longer takes input waits as a queued message.
            if (delivery == InputDeliveries.Steer && TakingInput(plugin, row.ConversationKey) is null)
                _inbox.SetDelivery(plugin, inputId, InputDeliveries.Queue);
            InboxChanged(plugin, subject, conversationId, row.ConversationKey);
            return true;
        }
    }

    /// <summary>
    /// Cancels an input of a person's conversation; false when the inbox no longer holds it, or when it is a sub-agent's report,
    /// which is no message of anyone's to withdraw: the work is done, and the assistant is told of it.
    /// </summary>
    public bool CancelInput(string plugin, string subject, string conversationId, string inputId)
    {
        InboxRow cancelled;
        lock (_admit)
        {
            if (_inbox.Get(plugin, inputId) is not { } row || row.Subject != subject || row.ConversationId != conversationId
                || WaitingReports.IsSubagents(row) || !_inbox.Remove(plugin, inputId))
                return false;
            InboxChanged(plugin, subject, conversationId, row.ConversationKey);
            cancelled = row;
        }

        // What the wake would have told, the person does not want to hear: told again, it would wake again.
        if (cancelled.Source?.Kind == InputSources.Work && Monitors is { } monitors)
            Track(monitors.CancelWakeAsync(plugin, subject, conversationId, cancelled.MessageId, CancellationToken.None));
        // A sub-agent whose task or follow-up it was works no longer, which the reports of the others may wait for.
        WorkMayStart(plugin);
        return true;
    }

    /// <summary>The queued input <paramref name="inputId"/> of the plugin, with the request it came with.</summary>
    public (InboxRow Row, TurnRequest Request)? QueuedInput(string plugin, string inputId) =>
        _inbox.Get(plugin, inputId) is { } row
        && JsonSerializer.Deserialize(row.Request, AgentContractsJsonContext.Default.TurnRequest) is { } request
            ? (row, request)
            : null;

    /// <summary>Removes a queued input that no turn is to answer.</summary>
    public void Discard(string plugin, InboxRow row)
    {
        lock (_admit)
            if (_inbox.Remove(plugin, row.Id))
                InboxChanged(plugin, row.Subject, row.ConversationId, row.ConversationKey);
    }

    /// <summary>
    /// The plugin's queued inputs whose turn is due, one list for each conversation that no turn takes input on and that is not
    /// <paramref name="skip"/> (one with an unfinished turn to resume first): its oldest input, with the reports told in the same
    /// turn (<see cref="WaitingReports"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A sub-agent's report waits until the conversation is <paramref name="idle"/>, one whose sub-agents were looked at and none
    /// works, or until <see cref="WaitingReports.Longest"/> after the first that waits. A report that arrived since they were
    /// looked at waits for the next look, which its arrival asks for. A message from the person ends the wait: the reports are told
    /// before it, in a turn of their own, since what it asks may be what they say.
    /// </para>
    /// <para>
    /// An input that waits, for the other sub-agents or for the model (<see cref="WaitsForModel"/>), holds up none behind it. A
    /// wake for followed work waits until the turn before it has ended whole, with what it told.
    /// </para>
    /// </remarks>
    public IReadOnlyList<IReadOnlyList<InboxRow>> Due(string plugin, IReadOnlySet<string> skip, IReadOnlySet<string> idle)
    {
        var due = new List<IReadOnlyList<InboxRow>>();
        var now = _clock.GetUtcNow();
        lock (_admit)
            foreach (var conversation in _inbox.All(plugin).GroupBy(r => r.ConversationKey))
            {
                if (skip.Contains(conversation.Key) || TakingInput(plugin, conversation.Key) is not null)
                    continue;
                var rows = conversation.Where(r => r.Delivery == InputDeliveries.Queue && !WaitsForModel(r)).ToList();
                var next = (rows.Any(r => r.Source is null) ? rows.FirstOrDefault(WaitingReports.IsSubagents) : null)
                    ?? rows.FirstOrDefault(r => !WaitingReports.IsSubagents(r) || idle.Contains(conversation.Key)
                        || now >= WaitingReports.Until(r, rows));
                if (next is not null && !(next.Source?.Kind == InputSources.Work && _lanes.ContainsKey($"{plugin}\n{conversation.Key}")))
                    due.Add(WaitingReports.With(next, rows));
            }

        return due;
    }

    /// <summary>The inputs of the inbox a turn that starts on <paramref name="row"/> takes, itself among them, oldest first.</summary>
    internal IReadOnlyList<InboxRow> TakenWith(InboxRow row) => WaitingReports.With(row, _inbox.Of(row.Plugin, row.ConversationKey));

    /// <summary>
    /// The oldest report of a sub-agent that waits in the conversation's inbox while no turn takes input there; null when none
    /// does, or when it waits for the model.
    /// </summary>
    internal InboxRow? ReportWaiting(string plugin, string conversationKey)
    {
        lock (_admit)
            return TakingInput(plugin, conversationKey) is not null
                ? null
                : _inbox.Of(plugin, conversationKey).FirstOrDefault(r => WaitingReports.IsSubagents(r) && !WaitsForModel(r));
    }

    /// <summary>Whether a sub-agent's report waits in the conversation's inbox.</summary>
    internal bool HoldsReport(string plugin, string conversationKey) =>
        _inbox.Of(plugin, conversationKey).Any(WaitingReports.IsSubagents);

    /// <summary>Each wait of sub-agents' reports in the inboxes, whichever the plugin, and when it ends whatever the others do.</summary>
    internal IReadOnlyList<ReportWait> ReportWaits() =>
        [.. _inbox.Reports()
            .GroupBy(r => (r.Plugin, r.ConversationKey, Attended: r.Source!.Attended == true))
            .Select(g => new ReportWait(g.Key.Plugin, g.Key.ConversationKey, WaitingReports.Until(g.First(), g)))];

    // The turn of the conversation that takes steered messages: the newest that has not closed to input.
    private HarnessTurn? TakingInput(string plugin, string conversationKey)
    {
        if (!_lanes.TryGetValue($"{plugin}\n{conversationKey}", out var lane))
            return null;
        for (var i = lane.Order.Count - 1; i >= 0; i--)
            if (_byId.TryGetValue(lane.Order[i], out var turn) && !turn.InputClosed && !turn.Finished)
                return turn;
        return null;
    }

    // The messages steered into the turn, taken from its conversation's inbox as the turn is about to ask the model.
    private IReadOnlyList<SteerInput> TakeSteers(HarnessTurn turn, bool closing)
    {
        lock (_admit)
        {
            if (turn.InputClosed)
                return [];
            var taken = _inbox.TakeSteers(turn.Plugin, turn.ConversationKey);
            if (taken.Count == 0)
            {
                if (closing)
                    turn.InputClosed = true;
                return [];
            }

            foreach (var row in taken)
            {
                // The message id names the turn that answered it, as a message that opened a turn names that one.
                _byMessage[MessageKey(turn.Plugin, row.Subject, row.MessageId)] = turn;
                turn.Publish(new InputDelivered(row.Id, row.Text, row.MessageId));
            }

            InboxChanged(turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, turn.ConversationKey);
            return [.. taken.Select(r => new SteerInput(r.Id, r.Text, r.MessageId))];
        }
    }

    // A turn closes to input before its end is written: a steer it did not take waits as a queued message, unless a
    // turn behind it on the conversation takes input.
    private void CloseInput(HarnessTurn turn)
    {
        lock (_admit)
        {
            if (turn.InputClosed)
                return;
            turn.InputClosed = true;
            if (TakingInput(turn.Plugin, turn.ConversationKey) is null
                && _inbox.QueueSteers(turn.Plugin, turn.ConversationKey) > 0)
                InboxChanged(turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, turn.ConversationKey);
        }
    }

    private void InboxChanged(string plugin, string subject, string conversationId, string key) =>
        _events.Publish(plugin, subject, new InboxUpdatedEvent
        {
            ConversationId = conversationId,
            Inputs = [.. _inbox.Of(plugin, key).Select(PendingOf)],
        });

    private static PendingInput PendingOf(InboxRow row) => new()
    {
        InputId = row.Id,
        Delivery = row.Delivery,
        Text = row.Text,
        MessageId = row.MessageId,
        Attachments = row.Attachments,
        Source = row.Source,
        CreatedAt = row.CreatedAt,
    };

    // The prompt a row was sent with, without the answers rendered into its text.
    private static string PromptOf(InboxRow row) =>
        JsonSerializer.Deserialize(row.Request, AgentContractsJsonContext.Default.TurnRequest)?.Prompt ?? "";

    /// <summary>
    /// Stops every turn running or waiting on <paramref name="turn"/>'s conversation ahead of it, which a rewind's turn does
    /// before its own begins: it gets the lane once they have ended and written their records.
    /// </summary>
    public void StopAhead(HarnessTurn turn)
    {
        string[] ahead;
        lock (_admit)
        {
            if (!_lanes.TryGetValue($"{turn.Plugin}\n{turn.ConversationKey}", out var lane))
                return;
            ahead = [.. lane.Order.TakeWhile(id => id != turn.Id)];
        }

        foreach (var id in ahead)
            Cancel(turn.Plugin, id);
    }

    /// <summary>Asks the turn to stop; true when the plugin has such a turn.</summary>
    public bool Cancel(string plugin, string turnId)
    {
        if (Find(plugin, turnId) is not { } turn)
            return false;

        turn.Cancel();
        Subagents?.StopChildren(turn);
        return true;
    }

    /// <summary>
    /// Stops everything the agent is doing: its inputs that wait are dropped first, so that nothing starts as the turns
    /// that run and wait are cancelled, and its shell commands end. Its monitors stand. Answers how many turns were asked to stop.
    /// </summary>
    public int Halt(string plugin)
    {
        foreach (var held in _inbox.All(plugin).GroupBy(r => (r.Subject, r.ConversationId)).Select(g => g.Key).ToList())
            ClearInbox(plugin, held.Subject, held.ConversationId);

        // The turns that wait go first, so none of them starts as the one ahead of it ends.
        var open = _byId.Values
            .Where(t => !t.Finished && string.Equals(t.Plugin, plugin, StringComparison.Ordinal))
            .OrderByDescending(t => t.StartedAt).ToList();
        foreach (var turn in open)
            Cancel(plugin, turn.Id);
        Shell?.StopAll(plugin);
        return open.Count;
    }

    private static string MessageKey(string plugin, string subject, string messageId) => $"{plugin}\n{subject}\n{messageId}";

    // ---- asks ---------------------------------------------------------------------------------

    /// <summary>
    /// A running call's ask (<see cref="HarnessTurn.Ask"/>), evaluated with the person's saved approvals; an ask
    /// left to the person is also told to who follows them.
    /// </summary>
    public async Task<(CallOutcome Outcome, PermissionDecision? Decision)> AskAsync(
        HarnessTurn turn, string callId, PermissionAskPost post, CancellationToken cancellationToken)
    {
        var approvals = await ApprovalsAsync(turn.Plugin, turn.Request.Person.Subject, cancellationToken);
        var here = await HereAsync(turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, cancellationToken);
        var (outcome, decision, asked) = turn.Ask(callId, post, approvals, here);
        if (asked is not null)
            Subagents?.Notify(turn.Plugin, turn.ConversationKey);
        if (asked is null)
            return (outcome, decision);

        // The notice is kept before the ask is told, so no answer can come ahead of it.
        var notifyAfter = turn.Attended ? null : await QuietUntilAsync(turn);
        _notices.Asked(turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, turn.Id, asked, notifyAfter);
        _events.Publish(turn.Plugin, turn.Request.Person.Subject, new PermissionAskedEvent
        {
            ConversationId = turn.Request.ConversationId,
            TurnId = turn.Id,
            Request = asked,
            NotifyAfter = notifyAfter,
        });
        return (outcome, decision);
    }

    /// <summary>
    /// The person's answer to an ask of one of their turns. <c>always</c> first saves an allow rule for each of
    /// the ask's saved patterns, then answers every other waiting ask of the person's turns it now allows.
    /// </summary>
    public async Task<ReplyOutcome> ReplyAsync(
        string plugin, string subject, string turnId, string requestId, PermissionReplyPost post, CancellationToken cancellationToken)
    {
        if (Find(plugin, turnId) is not { } turn || turn.Request.Person.Subject != subject)
            return ReplyOutcome.Unknown;
        if (turn.WaitingAsks().FirstOrDefault(a => a.RequestId == requestId) is not { } waiting)
            return turn.HasAsk(requestId) ? ReplyOutcome.Replied : ReplyOutcome.Unknown;

        if (post.Reply == PermissionReplies.Always)
            foreach (var pattern in waiting.Always)
                await _approvals.SaveAsync(plugin, subject, waiting.Permission, pattern, waiting.Title, _clock.GetUtcNow(), cancellationToken);

        var (outcome, settled) = turn.Reply(requestId, post.Reply, post.Message, post.Source);
        Replied(turn, settled);
        if (outcome != ReplyOutcome.Accepted || post.Reply != PermissionReplies.Always)
            return outcome;

        await SettleAllowedAsync(plugin, subject, cancellationToken);
        return outcome;
    }

    /// <summary>
    /// Raised, with the agent's id, when work may be waiting to start: a turn ended, so the input its conversation held can
    /// go on, an input was queued, a wake was held in a conversation's inbox, or what reports waited for is over.
    /// </summary>
    public event Action<string>? WorkChanged;

    /// <summary>Raised when a turn asks something of the app that embeds the harness.</summary>
    public event Action<HarnessTurn, HostCall>? HostAsked;

    /// <summary>Raised when a sub-agent's report was put in an inbox, whose wait for the others ends at a time.</summary>
    public event Action? ReportHeld;

    /// <summary>Says that work of the agent may be waiting to start.</summary>
    internal void WorkMayStart(string plugin) => WorkChanged?.Invoke(plugin);

    /// <summary>
    /// Raised, with the agent's id, the person's subject and the conversation's id, when a turn the person started has
    /// ended and its memory review with it: the conversation's next request is what it will stay until the person writes.
    /// </summary>
    public event Action<string, string, string>? Settled;

    private async Task SettleAsync(HarnessTurn turn, Task reviewed, Action<string, string, string> settled)
    {
        try
        {
            await reviewed;
        }
        catch (Exception)
        {
            // A review that failed is logged where it ran; the conversation has settled either way.
        }

        settled(turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId);
    }

    internal Monitors.MonitorBook? Monitors { get; set; }

    /// <summary>The conversations' shell commands, which a turn's <c>shell</c> tool runs; set by the book itself.</summary>
    internal Shell.ShellBook? Shell { get; set; }

    /// <summary>The conversations' sub-agents, which a turn's <c>subagent</c> tool acts on; set by the book itself.</summary>
    internal SubagentBook? Subagents { get; set; }

    // Each turn's run while it goes on, by the turn's id: a turn is over for whoever erases it once this is.
    private readonly ConcurrentDictionary<string, Task> _runOf = new(StringComparer.Ordinal);

    /// <summary>
    /// Stops everything of the person's conversations whose id <paramref name="which"/> takes: their queued inputs, their turns
    /// and their memory reviews. Completes once none of it can write any more, and forgets the logs of the turns that ended.
    /// </summary>
    internal async Task StopConversationsAsync(string plugin, string subject, Func<string, bool> which, CancellationToken cancellationToken)
    {
        while (true)
        {
            foreach (var held in _inbox.All(plugin).Where(r => r.Subject == subject && which(r.ConversationId)).Select(r => r.ConversationId).Distinct().ToList())
                ClearInbox(plugin, subject, held);

            var turns = _byId.Values.Where(t => t.Plugin == plugin && t.Request.Person.Subject == subject && which(t.Request.ConversationId)).ToList();
            foreach (var turn in turns.Where(t => !t.Finished).OrderByDescending(t => t.StartedAt))
                Cancel(plugin, turn.Id);
            var runs = turns.Select(t => _runOf.GetValueOrDefault(t.Id)).OfType<Task>().Where(r => !r.IsCompleted).ToList();
            if (runs.Count == 0)
            {
                foreach (var turn in turns)
                    Forget(turn);
                break;
            }

            await Task.WhenAll(runs).WaitAsync(cancellationToken);
        }

        if (_review is { } review)
            await review.StopAsync(plugin, key => ConversationKeys.Split(key) is { } split && split.Subject == subject && which(split.ConversationId)).WaitAsync(cancellationToken);
        if (_ways is { } ways)
            await ways.StopAsync(plugin, key => ConversationKeys.Split(key) is { } split && split.Subject == subject && which(split.ConversationId)).WaitAsync(cancellationToken);
    }

    /// <summary>Completes when nothing is asked of the model about a turn that has ended, nor is due to be.</summary>
    /// <remarks>A turn's end is told before what is asked of it is registered, so a turn that has its outcome is waited for first.</remarks>
    public async Task ReviewsIdleAsync()
    {
        await Task.WhenAll(_byId.Values.Where(t => t.Outcome is not null && !t.Finished).Select(t => _runOf.GetValueOrDefault(t.Id)).OfType<Task>());
        await Task.WhenAll(_review?.IdleAsync() ?? Task.CompletedTask, _ways?.IdleAsync() ?? Task.CompletedTask);
    }

    // Each admitted turn's run and each settle its end starts, until they complete.
    private readonly Lock _runsGate = new();
    private readonly List<Task> _runs = [];

    private void Track(Task run)
    {
        lock (_runsGate)
        {
            _runs.RemoveAll(t => t.IsCompleted);
            _runs.Add(run);
        }
    }

    /// <summary>
    /// Completes when no turn is running or waiting in its lane, and the work each turn's end does is over: its report to a
    /// parent, its memory review and its settle. A turn admitted meanwhile is waited for too.
    /// </summary>
    public async Task TurnsIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_runsGate)
            {
                _runs.RemoveAll(t => t.IsCompleted);
                pending = [.. _runs];
            }

            if (pending.Length == 0)
                return;
            await Task.WhenAll(pending);
        }
    }

    /// <summary>The time on the harness's clock.</summary>
    public DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>
    /// Lets every waiting ask of the person's turns go on that their approvals and their conversations' own rules now
    /// allow: after an <c>always</c>, or a rule a conversation now allows.
    /// </summary>
    public async Task SettleAllowedAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        var approvals = await ApprovalsAsync(plugin, subject, cancellationToken);
        foreach (var open in OpenTurnsOf(plugin, subject))
        {
            var here = await HereAsync(plugin, subject, open.Request.ConversationId, cancellationToken);
            Replied(open, [.. open.SettleAllowed(approvals, here).Select(r => new SettledAsk(r, PermissionReplies.Once, null, null))]);
        }
    }

    /// <summary>
    /// The allow rules a conversation's own rules and its mode come to: one for each permission they allow, on everything. What
    /// a mode decides, it decides alone.
    /// </summary>
    public async Task<IReadOnlyList<PermissionRule>> HereAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var mode = await ModeAsync(plugin, subject, conversationId, cancellationToken);
        return
        [
            .. (await _store.GetRulesAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken))
                .Where(r => r.Allowed && (mode is null || !ConversationMode.Decides.Contains(r.Permission)))
                .Select(r => r.Permission)
                .Concat(mode?.Allows ?? [])
                .Select(p => new PermissionRule { Permission = p, Pattern = "*", Action = PermissionActions.Allow }),
        ];
    }

    /// <summary>
    /// The mode a conversation is in now; null for an agent that offers none. A sub-agent is in its parent's, whenever that
    /// changes. One no longer offered, and a conversation nobody set, is in the first.
    /// </summary>
    internal async Task<ConversationMode?> ModeAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        if (_profiles?.Modes(plugin) is not { Count: > 0 } offered)
            return null;
        var holder = await ModeHolderAsync(plugin, subject, conversationId, cancellationToken);
        var set = (await _store.GetPreferencesAsync(plugin, ConversationKeys.Of(subject, holder), cancellationToken)).Mode;
        return offered.FirstOrDefault(m => m.Id == set) ?? offered[0];
    }

    /// <summary>The model a conversation is answered by. A sub-agent has its parent's, and one that is no longer there is the one conversations begin with.</summary>
    internal async Task<ServedModel> ModelAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        if (_models.Models.Count == 1)
            return _models.Default;
        var holder = await ModeHolderAsync(plugin, subject, conversationId, cancellationToken);
        return _models.Find((await _store.GetPreferencesAsync(plugin, ConversationKeys.Of(subject, holder), cancellationToken)).Model);
    }

    /// <summary>The conversation whose mode and model this one has: its parent for a sub-agent's, itself for any other.</summary>
    internal async Task<string> ModeHolderAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        (Subagents is null ? null : await Subagents.ParentIdAsync(plugin, subject, ConversationKeys.Of(subject, conversationId), cancellationToken))
        ?? conversationId;

    private void Replied(HarnessTurn turn, IReadOnlyList<SettledAsk> settled)
    {
        if (settled.Count > 0)
            Subagents?.Notify(turn.Plugin, turn.ConversationKey);
        foreach (var answered in settled)
        {
            _notices.AskSettled(turn.Plugin, answered.Request.RequestId);
            _events.Publish(turn.Plugin, turn.Request.Person.Subject, new PermissionRepliedEvent
            {
                ConversationId = turn.Request.ConversationId,
                TurnId = turn.Id,
                RequestId = answered.Request.RequestId,
                Reply = answered.Reply,
                Message = answered.Message,
                Source = answered.Source,
                RepliedAt = answered.RepliedAt,
            });
        }
    }

    /// <summary>The person's saved approvals under <paramref name="plugin"/>, as allow rules.</summary>
    public async Task<IReadOnlyList<PermissionRule>> ApprovalsAsync(string plugin, string subject, CancellationToken cancellationToken) =>
        [.. (await _approvals.ListAsync(plugin, subject, cancellationToken))
            .Select(a => new PermissionRule { Permission = a.Permission, Pattern = a.Pattern, Action = PermissionActions.Allow })];

    /// <summary>Has what answers the turns let go of what it keeps of deleted conversations, by their store keys.</summary>
    internal Task ForgetAsync(string plugin, IReadOnlyList<string> conversations, CancellationToken cancellationToken) =>
        _runner.ForgetAsync(plugin, conversations, cancellationToken);

    // ---- running ------------------------------------------------------------------------------

    private async Task RunAsync(HarnessTurn turn, Lane lane)
    {
        var holdsLane = false;
        try
        {
            await lane.Gate.WaitAsync(turn.Token);
            holdsLane = true;
            // What is asked in the background of the turn before gives way to the person.
            if (_ways is { } ways)
                await ways.StopAsync(turn.Plugin, key => key == turn.ConversationKey);
            turn.Running = true;
            // The model is brought back, if it is away, before the turn reads or writes anything: what follows counts tokens
            // and measures the window. It stays for the turn, and for a while after it.
            // The model that answers the conversation is in use from then on. A sub-agent's turn is one its parent's waits for.
            var person = turn.Request.Person.Subject;
            var child = await ModeHolderAsync(turn.Plugin, person, turn.Request.ConversationId, turn.Token) != turn.Request.ConversationId;
            var model = await ModelAsync(turn.Plugin, person, turn.Request.ConversationId, turn.Token);
            using var attended = await _presence.AttendAsync(turn.Attended, model.Id, joins: child, turn.Token);
            turn.Model = attended;
            await ExecuteAsync(turn);
        }
        catch (OperationCanceledException) when (turn.Token.IsCancellationRequested)
        {
            turn.Publish(new TurnFailed("cancelled", "The turn was cancelled."));
        }
        catch (BackendAwayException away)
        {
            _logger.LogWarning("Turn {Turn} of {Plugin} found the model away, and it could not be brought back", turn.Id, turn.Plugin);
            turn.Publish(new TurnFailed("assistant_failed", away.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Turn {Turn} of {Plugin} failed", turn.Id, turn.Plugin);
            turn.Publish(new TurnFailed("assistant_failed", "The assistant failed."));
        }
        finally
        {
            // An ask still waiting ends with its turn, rejected, and the person's other surfaces are told.
            foreach (var ask in turn.WaitingAsks())
            {
                _notices.AskSettled(turn.Plugin, ask.RequestId);
                _events.Publish(turn.Plugin, turn.Request.Person.Subject, new PermissionRepliedEvent
                {
                    ConversationId = turn.Request.ConversationId,
                    TurnId = turn.Id,
                    RequestId = ask.RequestId,
                    Reply = PermissionReplies.Reject,
                    Lapsed = true,
                });
            }

            // What the turn showed of followed work is told, before anything behind it reads what is news.
            if (Monitors is { } following)
                await SettleWorkAsync(turn, following);
            // Counted before the end is told, so a status asked for at the end has the turn.
            _usage.TurnEnded(turn.Plugin);
            // The end is told before the turn behind this one is let in, so a follower reads them in order.
            var (silent, notifyAfter) = await ReachOfAsync(turn);
            var ended = turn.Outcome ?? TurnEndOutcomes.Error;
            if (!silent && !turn.FromWork && ended != TurnEndOutcomes.Cancelled && (!turn.Attended || !_events.Followed(turn.Plugin, turn.Request.Person.Subject)))
                _notices.TurnEnded(turn, ended, notifyAfter);
            _events.Publish(turn.Plugin, turn.Request.Person.Subject, new TurnEndedEvent
            {
                ConversationId = turn.Request.ConversationId,
                TurnId = turn.Id,
                Outcome = ended,
                Silent = silent ? true : null,
                NotifyAfter = notifyAfter,
            });
            if (_agents is { } agents)
                Track(agents.TurnEndedAsync(turn.Plugin, turn.Request.ConversationId, turn.Id));
            if (holdsLane)
                lane.Gate.Release();
            // Registered before the turn is finished, so whoever waits on the turn's end finds the review.
            var reviewed = turn.ReviewBasis is { } asked && _review is { } review ? review.Start(turn, asked) : Task.CompletedTask;
            if (turn.ReviewBasis is { } basis && _ways is { } learning)
                reviewed = Task.WhenAll(reviewed, learning.Start(turn, basis));
            Subagents?.Ending(turn);
            turn.Finish();
            ReleaseLane(turn, lane);
            if (Subagents is { } subagents)
                await subagents.TurnEndedAsync(turn);
            // A change a monitor woke the conversation for, which the assistant found nothing to tell about, was not what
            // the monitor waits for: it watches on.
            if (silent && turn.Source is { Kind: InputSources.Monitor } monitorSource && Monitors is { } monitors)
                await monitors.WatchOnAsync(turn.Plugin, turn.Request.Person.Subject, monitorSource.Id, CancellationToken.None);
            WorkChanged?.Invoke(turn.Plugin);
            if (turn.Attended && Settled is { } settled)
                Track(SettleAsync(turn, reviewed, settled));
            RetainAudio(turn);
            _ = RetireAsync(turn);
        }
    }

    private async Task SettleWorkAsync(HarnessTurn turn, Monitors.MonitorBook monitors)
    {
        try
        {
            await monitors.SettleAsync(
                turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, turn.AnswersMessage,
                failed: turn.Outcome is null or TurnEndOutcomes.Error, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "What turn {Turn} told of the work it follows could not be kept", turn.Id);
        }
    }

    // What the conversation (<paramref name="key"/>, its store key) made after <paramref name="since"/> that still stands in the
    // world and that taking the conversation back does not undo: its monitors that stand, and the
    // sub-agents it started that have not been stopped. Every one when <paramref name="since"/> is null.
    private async Task<IReadOnlyList<string>> StandingSinceAsync(
        string plugin, string subject, string key, DateTimeOffset? since, CancellationToken token)
    {
        var lines = new List<string>();

        if (Monitors is { } monitors)
            foreach (var monitor in await monitors.OfAsync(plugin, subject, ConversationKeys.IdOf(subject, key), token))
                if ((since is null || monitor.CreatedAt > since) && monitor.EndedAt is null)
                    lines.Add(monitor.Source == MonitorSources.Work
                        ? $"Work you started: {monitor.Description}. It goes on."
                        : $"Your monitor: {monitor.Description} ({monitor.Id}). It stands.");

        if (Subagents is { } subagents)
            foreach (var child in await subagents.InfosAsync(plugin, key, token))
                if ((since is null || child.CreatedAt > since) && child.State != SubagentStates.Stopped)
                    lines.Add($"Your sub-agent: {child.Description} ({child.State}).");

        return lines;
    }

    /// <summary>
    /// Where the line between a run and the person is drawn: whether a turn nobody started says nothing (its whole reply
    /// is <see cref="SilentReply.Marker"/>), and until when a notification of its end is held (the end of the person's quiet
    /// hours, when it ended inside them). The front sends the push and honours both; a turn a person started is never held.
    /// </summary>
    private async Task<(bool Silent, DateTimeOffset? NotifyAfter)> ReachOfAsync(HarnessTurn turn)
    {
        // A sub-agent's end is told to its parent, in a report, and not to the person.
        if (turn.Source?.Kind == InputSources.Subagent)
            return (true, null);
        if (turn.Attended)
            return (false, null);

        var silent = turn.Outcome == TurnEndOutcomes.Ok && SilentReply.Is(turn.FinalText);
        return silent ? (true, null) : (false, await QuietUntilAsync(turn));
    }

    /// <summary>When the person's quiet hours end, if the turn's moment falls inside them.</summary>
    private async Task<DateTimeOffset?> QuietUntilAsync(HarnessTurn turn)
    {
        try
        {
            var facts = await _personStore.ListFactsAsync(turn.Request.Person.Subject, CancellationToken.None);
            var hours = facts.FirstOrDefault(f => string.Equals(f.Key, QuietHours.Field, StringComparison.Ordinal))?.Value;
            return hours is null ? null : QuietHours.EndAfter(hours, await _zone.ResolveAsync(turn.Request, CancellationToken.None), _clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the quiet hours of the person of turn {Turn}", turn.Id);
            return null;
        }
    }

    // Finished turns that hold audio, oldest first. Called under no lock; takes _audio.
    private readonly List<HarnessTurn> _spoken = [];
    private readonly Lock _audio = new();

    // A finished turn's audio counts against the budget; past it the oldest finished turns are forgotten
    // whole, exactly as retention forgets them. A running turn is not in the list.
    private void RetainAudio(HarnessTurn turn)
    {
        List<HarnessTurn> evicted = [];
        lock (_audio)
        {
            if (turn.AudioBytes > 0)
                _spoken.Add(turn);

            var held = _spoken.Sum(t => t.AudioBytes);
            while (held > _options.AudioRetentionBytes && _spoken.Count > 0)
            {
                var oldest = _spoken[0];
                _spoken.RemoveAt(0);
                held -= oldest.AudioBytes;
                evicted.Add(oldest);
            }
        }

        foreach (var gone in evicted)
            Forget(gone);
    }

    private void Forget(HarnessTurn turn)
    {
        _byId.TryRemove(new KeyValuePair<string, HarnessTurn>(turn.Id, turn));
        _runOf.TryRemove(turn.Id, out _);
        // Its own message id, and those of the inputs it started on or was steered with.
        foreach (var named in _byMessage.Where(m => ReferenceEquals(m.Value, turn)))
            _byMessage.TryRemove(named);
        lock (_audio)
            _spoken.Remove(turn);
        turn.Dispose();
    }

    private void ReleaseLane(HarnessTurn turn, Lane lane)
    {
        lock (_admit)
        {
            lane.Order.Remove(turn.Id);
            if (--lane.Count > 0)
                return;

            _lanes.Remove($"{turn.Plugin}\n{turn.ConversationKey}");
        }

        lane.Gate.Dispose();
    }

    private async Task RetireAsync(HarnessTurn turn)
    {
        try
        {
            await Task.Delay(_options.LogRetention, _shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Forget(turn);
    }

    private async Task ExecuteAsync(HarnessTurn turn)
    {
        var request = turn.Request;
        var registered = turn.Profile;
        var token = turn.Token;

        // The zone every local time of the turn is stated and converted in, resolved once.
        var zone = await _zone.ResolveAsync(request, token);
        // What the turn reads of the person before the conversation: the profile's fields that hold something.
        var preamble = await _person.PreambleAsync(registered.Profile, turn.Plugin, request.Person.Subject, zone, token, _clock);

        // What the conversation still holds from earlier turns: a skill loaded (loading it again returns
        // a stub) and the deferred tools brought in (they stay callable).
        var conversation = turn.ConversationKey;
        // An unfinished turn this harness started is continued by a resume and ended as interrupted by any other turn, so
        // the replay below holds every turn that has steps and the turn about to run holds only its own. A continuation
        // picks up the conversation's last turn, which it reads as it stands.
        UnfinishedTurn? resumed = null;
        ConversationEntry? continued = null;
        if (request.Resume)
        {
            resumed = await _store.GetUnfinishedAsync(turn.Plugin, conversation, token);
            if (resumed is null)
            {
                turn.Publish(new TurnFailed("assistant_failed", "The conversation holds no unfinished turn."));
                return;
            }

            // A turn nobody started stays unattended when it picks up again.
            if (resumed.Entry.Turn?.Unattended == true)
                turn.Attended = false;
            if (resumed.Entry.Turn is { } first)
            {
                turn.BeganAt = first.StartedAt;
                turn.AnswersMessage = first.MessageId ?? turn.AnswersMessage;
                turn.FromWork = first.Source?.Kind == InputSources.Work;
            }
        }
        else if (request.Continue)
        {
            continued = await _store.GetContinuationAsync(turn.Plugin, conversation, token);
            if (continued is null)
            {
                turn.Publish(new TurnFailed("assistant_failed", "The conversation holds no turn to continue."));
                return;
            }
        }

        await _store.InterruptUnfinishedAsync(turn.Plugin, conversation, resumed?.TurnKey, token);
        // A rewind takes the conversation back as its turn begins, after the turns it stops have written their ends.
        if (request.RewindThrough is { } rewindThrough)
        {
            if (await _store.RewindAsync(turn.Plugin, conversation, rewindThrough, token) == RewindOutcome.NotATurn)
            {
                turn.Publish(new TurnFailed(HarnessErrors.RewindUnknown, "The conversation holds no such turn to go back to."));
                return;
            }

            _events.Publish(turn.Plugin, request.Person.Subject, new ConversationUpdatedEvent
            {
                ConversationId = request.ConversationId, Change = ConversationChanges.Rewound,
            });
        }

        var replay = await _store.GetReplayAsync(turn.Plugin, conversation, token);
        var replayed = replay.Turns.Select(e => e.Turn).OfType<ConversationTurnRecord>().ToList();
        // A section of the agent's knowledge beside a message the conversation still replays is in front of the model.
        var knowledgeAbove = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var earlier in replayed)
        {
            foreach (var use in earlier.Memories ?? [])
            {
                if (use.Knowledge)
                    knowledgeAbove[use.Key] = earlier.StartedAt;
            }
        }

        // The agent's own lines are read while the memory is searched, so the turn waits for the longer of the two.
        var beside = turn.Source is null && turn.Attended && resumed is null && continued is null
            && _agents?.Serves(turn.Plugin) == true && _profiles?.Beside(turn.Plugin) is { } besideTool
                ? BesideMessage.ReadAsync(
                    _agents,
                    new AgentCall
                    {
                        Agent = turn.Plugin,
                        Subject = request.Person.Subject,
                        Tool = besideTool,
                        Arguments = ToolSchema.ParseSchema("{}"),
                        ConversationId = request.ConversationId,
                        TurnId = turn.Id,
                        CallId = turn.Id + "-beside",
                        Attended = true,
                        TimeZone = zone.Id,
                        TurnStartedAt = turn.BeganAt,
                    },
                    _clock, _logger, token)
                : Task.FromResult<string?>(null);
        var helper = _profiles?.HelperUnder(turn.Plugin, registered.Hash)?.Helper;
        var composed = await _reminder.ComposeAsync(
            new ReminderRequest(
                turn.Plugin, request, zone, knowledgeAbove, _profiles?.Knowledge(turn.Plugin), registered.Profile.Memory != false,
                turn.Source is null ? replayed : null, _profiles?.LearnsAfter(turn.Plugin) is not null),
            token);
        var reminder = composed.Text;
        // The entries put beside the message, for the person to see what the answer drew on.
        if (composed.MemoryUses.Count > 0)
            turn.Publish(new MemoryUsed([.. composed.MemoryUses.Select(ConversationShapes.MemoryUseOf)]));
        // What was said in other conversations that answers the message; a turn nobody asked anything in, or that goes on, searches for
        // nothing. A sub-agent has no search: whoever asked it has one.
        var parentId = Subagents is null ? null : await Subagents.ParentIdAsync(turn.Plugin, request.Person.Subject, conversation, token);
        var searched = new PastScope(turn.Plugin, request.Person.Subject, PastQuotes.NameOf(request.Person.DisplayName), conversation, registered.Family, zone);
        var past = _past is null
            ? null
            : parentId is not null ? _past.None(searched)
            : await _past.BeginAsync(
                searched,
                turn.Source is null && resumed is null && continued is null ? request.Prompt : null, replayed, resumed?.Entry.Turn, token);
        if (past?.Section is { } quoted)
        {
            reminder = TurnReminder.With(reminder, quoted);
            turn.Publish(new PastFound(past.Shown(past.Found)));
        }

        if (await beside is { } lines)
            reminder = TurnReminder.With(reminder, lines);

        // A branch is told what happened in the conversation it was made from after its cut, and a conversation taken back to an
        // earlier message what happened after that cut; a branch that was taken back is told both, each under its own lead.
        List<DecisionsSince.Cut> cuts = [];
        if (await _store.GetBranchSourceAsync(turn.Plugin, conversation, token) is { } origin)
        {
            var cut = origin.ThroughRecordId ?? 0;
            var parentHistory = await _store.GetHistoryAsync(turn.Plugin, origin.ParentConversationId, token);
            IReadOnlyList<string>? standing = replayed.Any(t => t.ConversationId == conversation)
                ? null
                : await StandingSinceAsync(
                    turn.Plugin, request.Person.Subject, origin.ParentConversationId,
                    parentHistory.FirstOrDefault(e => e.Turn is not null && e.Id == cut)?.Turn?.CompletedAt, token);
            cuts.Add(new DecisionsSince.Cut(
                DecisionsSince.BranchLead,
                [.. parentHistory.Where(e => e.Turn is not null && e.Id > cut).Select(e => e.Turn!)],
                standing));
        }

        if (await _store.GetRewindAsync(turn.Plugin, conversation, token) is { } rewind)
            cuts.Add(new DecisionsSince.Cut(
                DecisionsSince.RewindLead, rewind.Turns,
                rewind.Opening
                    ? await StandingSinceAsync(turn.Plugin, request.Person.Subject, conversation, rewind.CutAt, token)
                    : null,
                rewind.Opening));

        var mode = await ModeAsync(turn.Plugin, request.Person.Subject, request.ConversationId, token);
        if (ConversationMode.NoteFor(mode, replayed, child: parentId is not null) is { } allowed)
            reminder = TurnReminder.With(reminder, allowed);

        if (DecisionsSince.Block(replayed, conversation, cuts) is { } decided)
            reminder = TurnReminder.With(reminder, decided);
        // A monitor's wake the person asked to hear (its time came, what it waited for happened, its time ran out) always has
        // something to tell; only a wake on any change of a result may have nothing yet.
        var awaited = turn.Source is { Kind: InputSources.Monitor } woke && Monitors is not null
            && await Monitors.AwaitedAsync(turn.Plugin, request.Person.Subject, woke.Id, token);
        // News of followed work the person is to hear is told; a part that ended well may be left unsaid.
        awaited |= turn.FromWork && Monitors is { } followed
            && await followed.TellsAsync(turn.Plugin, request.Person.Subject, request.ConversationId, turn.AnswersMessage, token);
        if (!turn.Attended && turn.Source?.Kind != InputSources.Subagent && !awaited)
            reminder = TurnReminder.With(reminder, SilentReply.Note);
        if (Monitors is not null
            && await Monitors.ReminderAsync(turn.Plugin, request.Person.Subject, request.ConversationId, zone, token) is { } watching)
            reminder = TurnReminder.With(reminder, watching);
        // A person's message has how the conversation's work stands beside it; a wake's own text says it.
        if (Monitors is not null && turn.Source is null && !request.Resume && !request.Continue
            && await Monitors.BesideMessageAsync(turn.Plugin, request.Person.Subject, request.ConversationId, turn.AnswersMessage, token) is { } work)
            reminder = TurnReminder.With(reminder, work);
        // The prefix on the window the model has now: its deferred tools are declared, or bridged past the window's share.
        var prompt = await registered.Prompts.CurrentAsync(token);
        // The search of past conversations is each person's to switch off, and is then not in their tools.
        if (past is { Offered: false })
            prompt = prompt with { Tools = [.. prompt.Tools.Where(t => t.Name != BaseTools.SearchConversations)] };
        var deferred = new DeferredTools(
            registered.Profile, DeferredTools.DescribedIn(replayed, registered.Profile), bridged: prompt.Bridged.Count > 0);

        // A skill brings in the deferred tools it names: callable from then on, named in its result. Loaded again, it
        // names its tools and how to call them, which a model that loads it again is looking for.
        var skills = new SkillTools(
            registered.Profile.Skills, SkillTools.LoadedIn(replayed),
            skill => skill.AllowedTools is { Count: > 0 } allowed ? deferred.OfferForSkill(allowed) : null,
            skill => skill.AllowedTools is { Count: > 0 } allowed ? deferred.ForSkillAgain(allowed) : null);
        var scope = new SubagentScope(
            turn.Plugin, request.Person.Subject, request.Person.DisplayName, request.ConversationId, registered.Hash, zone.Id,
            turn.Attended, parentId);
        if (prompt.Tools.Any(t => t.Name == BaseTools.Shell) && Shell?.ChangedDirectory(scope) is { } directory)
            reminder = TurnReminder.With(reminder, $"Working directory: {directory}");
        if (Shell?.TakeStopped(scope) is { Count: > 0 } stopped)
            reminder = TurnReminder.With(reminder, string.Join('\n', stopped));
        var baseTools = new BaseToolHost(
            turn.Plugin, registered.Profile, request.Person.Subject, request.ConversationId, _memories, _memoryOptions,
            _personStore, _person, _personLimits, _fetcher, _search, skills, deferred, _options,
            _images, _imageInput,
            new ImageContext(turn.Plugin, request.Person.Subject, request.ConversationId, request.Person.DisplayName),
            request.MayDraw
                && PermissionRules.Evaluate(PermissionRules.GenerateImage, [], registered.Profile.Permissions).Effect != PermissionActions.Deny,
            turn.Publish,
            Subagents,
            scope,
            // The line a turn saves comes from the message it answers; a turn nobody started has no message of the person's.
            turn.Attended
                ? new MemorySource(MemorySource.Message, resumed?.Entry.Turn?.StartedAt ?? turn.StartedAt, null, request.MessageId)
                : null,
            _clock,
            zone,
            // A private entry is opened by the host that sealed it, where the harness has one.
            _options.PrivateMemory ? (callId, entry, cancel) => turn.OpenPrivateAsync(callId, entry.Key, entry.Summary, cancel) : null,
            request.MayManageKnowledge,
            _pages is { } pages
                ? new KeepTool(
                    pages,
                    new PageScope(
                        turn.Plugin, request.Person.Subject, request.ConversationId, zone,
                        turn.Attended
                            ? new MemorySource(MemorySource.Message, resumed?.Entry.Turn?.StartedAt ?? turn.StartedAt, null, request.MessageId)
                            : null)
                    { Asked = turn.Source is null ? request.Prompt : null },
                    cancel => FileSpace.AttachedAsync(turn.Plugin, conversation, resumed?.Attachments ?? turn.Attachments, _store, _attachments, cancel),
                    async (key, cancel) => _reading is null ? null
                        : (await _reading.ReadAsync(turn.Plugin, request.Person.Subject, key, MemoryReading.Family, cancel)).Value)
                : null,
            past,
            _outdated);
        // A tool that asked the person last turn gets the answers this turn carries, before the model is
        // asked anything; a message without them leaves the question lapsed, and the model is told.
        ToolResume? resume = null;
        IReadOnlyList<LlmToolCall> opening = [];
        if (ToolResume.PendingIn(replayed) is { } asked)
        {
            if (request.Answers is { Count: > 0 } answers)
            {
                resume = new ToolResume("ans_" + Guid.NewGuid().ToString("N"), asked.Question!.Resume, answers);
                opening = [new LlmToolCall(asked.Name, asked.Arguments, resume.CallId)];
            }
            else
            {
                reminder = TurnReminder.With(reminder, ToolResume.LapsedNote(asked));
            }
        }

        var attached = resumed?.Attachments ?? turn.Attachments;
        var changing = registered.Profile.Tools
            .Where(t => t.Class is ToolClasses.Write or ToolClasses.Reversible).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        // What a provisional turn holds back: the agent's tools that change something, and the harness's own that do.
        var holds = new HashSet<string>(changing, StringComparer.Ordinal);
        foreach (var tool in prompt.Tools.Where(t => t.Kind is ToolClasses.Write or ToolClasses.Reversible))
            holds.Add(tool.Name);
        var plugin = new AgentToolDispatcher(
            turn, baseTools, _options.DefaultToolTimeout, this, _agents, zone.Id, resume,
            new FileSpace(registered.Profile, turn.Plugin, conversation, attached, _store, _attachments, new KnowledgeMount(_person.Engine, _person.Knowledge, turn.Plugin)),
            // A helper holds nothing of the person's but the words they asked with, and those are what it searches for.
            helper is not null ? null : new WebAsks(
                _store, turn.Plugin, conversation,
                turn.Source is null ? AnswerText.Of(request.Prompt, request.Answers) : null, attached.Count > 0,
                turn.Source is { Kind: not InputSources.Subagent }, registered.Profile.Mount?.Path,
                past: past is { Found.Count: > 0 }),
            Monitors,
            new Monitors.MonitorScope(turn.Plugin, request.Person.Subject, request.Person.DisplayName, request.ConversationId, registered.Profile, zone)
            {
                Asked = turn.Source is null ? request.Prompt : null,
                WokenBy = turn.Source is { Kind: InputSources.Monitor } waking ? waking.Id : null,
            },
            prompt.Tools.Any(t => t.Name == BaseTools.Shell) ? Shell : null, scope);
        // What a reply's claim of a change is held against: the agent's tools and the harness's own, declared or bridged.
        var counted = new HashSet<string>(holds, StringComparer.Ordinal);
        foreach (var tool in DeferredBaseTools.For(registered.Profile).Where(t => t.Kind is ToolClasses.Write or ToolClasses.Reversible))
            counted.Add(tool.Name);
        var dispatcher = new MeasuringToolDispatcher(plugin, counted.Contains);
        // A bridge call refused before it ran tried the change its tool, or a skill named as its tool, makes: a reply that
        // says it was made is then held to that.
        var bridge = prompt.Bridged.Count == 0
            ? null
            : new ToolBridge(
                prompt.Bridged, deferred.BridgeAnswer,
                name =>
                {
                    if (counted.Contains(name) || deferred.SkillChanges(name, counted.Contains))
                        MeasuredValues.NoteChange(made: false);
                });

        // The conversation's own switch applies when the turn does not set one.
        var preferences = await _store.GetPreferencesAsync(turn.Plugin, conversation, token);

        // What the reply answers: a continuation answers the turn it picks up after.
        var userText = resumed?.Entry.Turn!.UserPrompt ?? continued?.Turn!.UserPrompt ?? AnswerText.Of(request.Prompt, request.Answers);
        var review = ProfileReplyReview.Create(
            registered.Profile,
            (check, fault, resolution) => _logger.LogInformation(
                "Turn {Turn} of {Plugin}: reply check {Check} found {Fault}, resolved by {Resolution}",
                turn.Id, turn.Plugin, check.Name, fault.Detail ?? "a fault", resolution),
            deferredLook: true,
            Monitors is { } monitors && prompt.Tools.Any(t => t.Name == TheKrystalShip.Harness.Monitors.MonitorTool.Name)
                // A command in the background and a sub-agent bring the assistant back as a monitor does, so a promise to
                // report is backed by either.
                ? () => monitors.Standing(turn.Plugin, request.Person.Subject, request.ConversationId) || Shell?.WillReport(scope) == true
                    || Subagents?.WillReportAsync(turn.Plugin, conversation, token).GetAwaiter().GetResult() == true
                : null,
            check => _hooks?.IsOn(turn.Plugin, check) ?? (check != ReplyChecks.DeferredLookName || _options.DeferredLookCheck));

        // The ledger the figures check reads is opened here, in the flow the loop runs on.
        using var ledger = ProfileReplyReview.BeginTurn(userText, reminder, prompt.SystemPrompt);

        // A resumed turn's earlier results back what its reply may state, and its earlier calls are what the turn did.
        foreach (var done in resumed?.Rounds.SelectMany(r => r.Results) ?? [])
        {
            MeasuredValues.Note(done.Summary);
            if (counted.Contains(done.Name.Name))
                MeasuredValues.NoteChange(made: !done.IsError);
        }

        // A change the reply may be describing though this turn made none: one an earlier turn made, one a summary may tell
        // of, one of the conversation this was branched from, or what the work that started the turn did.
        if (turn.Source is not null || cuts.Count > 0 || !string.IsNullOrEmpty(replay.Summary)
            || replayed.SelectMany(t => t.Tools).Any(c =>
                !c.IsError && (counted.Contains(c.Name.Name) || c.Kind is ToolClasses.Write or ToolClasses.Reversible)))
            MeasuredValues.NoteEarlierChange();

        // What backs a claim beside the tools' results: the live context, and what the conversation said
        // before (the model reads it as its history, and each reply in it passed the same review). An earlier
        // message's reminder is replayed with it, and a note that stands there is not written out again.
        MeasuredValues.NoteContext(reminder);
        if (preamble is not null)
            MeasuredValues.NoteContext(preamble);
        MeasuredValues.NoteHistory(string.Join(
            '\n', replayed.SelectMany(t => new[] { t.UserPrompt, t.Reminder, t.Final })
                .Prepend(replay.Summary).Where(s => !string.IsNullOrEmpty(s))));

        // A picture the person attached, to this message or to one the conversation replays, is in front of the model as
        // a tool's is: a figure read there is in no text to hold the reply to.
        if (attached.Any(a => a.Attachment.Kind == TurnAttachment.Image)
            || replayed.Any(t => t.Attachments?.Any(a => a.Kind == TurnAttachment.Image) == true))
            MeasuredValues.NotePictures();

        var agentTurn = new AgentTurn
        {
            Plugin = turn.Plugin,
            ConversationId = conversation,
            UserPrompt = continued is null ? userText : "",
            Continuation = continued is not null,
            ContinuesKey = continued?.Turn!.TurnKey,
            Unattended = !turn.Attended,
            Source = turn.Source is { } source ? SourceShapes.Stored(source) : null,
            MessageId = resumed is not null ? resumed.Entry.Turn!.MessageId : request.MessageId,
            Attachments = attached,
            UserDisplay = request.Person.DisplayName,
            SystemPrompt = prompt.SystemPrompt,
            Preamble = preamble,
            Tools = prompt.Tools,
            Bridge = bridge,
            // A list written while nothing may be changed is the plan, and holds no turn until it is done.
            TodoGate = mode is not { ChangesNothing: true } && (_hooks?.IsOn(turn.Plugin, TurnGates.Todo) ?? true),
            // Not for a command in the background: a server left running would keep the list from ever holding a turn.
            ReportsToCome = Subagents is { } subagents ? cancel => subagents.WillReportAsync(turn.Plugin, conversation, cancel) : null,
            // A helper's job is over when its tool says so; what the person writes to it later is a message like any.
            Hooks = [.. helper is { Until: { } until, UntilNote: { } untilNote } && turn.Source?.Kind == InputSources.Subagent
                    ? (ITurnHook[])[new UntilHook(until, untilNote)] : [], new ReplyReviewHook(review, check => _hooks?.TitleOf(turn.Plugin, check) ?? check), .. _hooks?.WrittenFor(turn.Plugin, request.ConversationId) ?? []],
            // The dispatcher, which keeps what was changed, never sees a call a hook stopped.
            CallStopped = (tool, held) =>
            {
                if (counted.Contains(tool))
                    MeasuredValues.NoteChange(made: false, turnedAway: held);
            },
            Think = request.Switches.Think ?? preferences.Think ?? helper?.Think ?? _backend.Think,
            PromptFamily = registered.Family,
            Reminder = reminder,
            MemoryUses = composed.MemoryUses,
            PastFound = past?.Found,
            PastDrawnOn = past is null ? null : past.DrawnOn,
            Dispatcher = dispatcher,
            RoomMade = baseTools.RoomMade,
            Files = plugin,
            OpeningCalls = opening,
            Resume = resumed,
            Abandoned = () => turn.Abandoned,
            // Hermes's hard stops end a turn that runs away; a person following it stops it themselves.
            HardStopWhen = () => !turn.Followed,
            Steps = registered.Profile.Steps,
            BudgetWarningRatio = registered.Profile.BudgetWarningRatio,
            Steers = (closing, _) => ValueTask.FromResult(TakeSteers(turn, closing)),
            // A provisional turn's calls that change something wait for its settle before they are announced.
            Holds = turn.Provisional is { } gate ? tool => holds.Contains(tool) ? gate.Settled : null : null,
        };

        // An agent without memory has nothing to review a turn into.
        if (registered.Profile.Memory != false)
            turn.ReviewBasis = agentTurn;

        // Read aloud while it is written, when the turn asked for it and this host can speak. The reader is
        // fed the text as it is told; nothing waits for it until the reply is complete.
        await using var spoken = request.Speak
            ? _speech.Begin(
                request.SpeechFormat,
                (mime, audio, sentence) => turn.Publish(new SentenceSpoken(mime, Convert.ToBase64String(audio), sentence)),
                token)
            : null;

        // A spoken turn is not over when its last word is written: the last sentence is still being
        // synthesised. Its end is held until the audio has caught up, because it is what a client
        // tears its turn down on.
        TurnReplied? ending = null;

        await foreach (var agentEvent in _runner.RunStreamAsync(agentTurn, token))
        {
            var did = EventOf(agentEvent);
            switch (did)
            {
                case TurnFailed when agentEvent.Hook is { } fault:
                    // The reason stands in the operators' list alone (HookBook.List).
                    var broken = _hooks?.Broke(turn.Plugin, fault) is { } broke ? broke with { Reason = null } : null;
                    did = new TurnFailed("interrupted", HookText.BrokenFor(fault with { Title = broken?.Title ?? fault.Title }), broken);
                    break;
                case TurnReplied replied:
                    // The conversations the reply drew on, as the turn was recorded with them.
                    if (past is not null && replied.Text.Length > 0)
                        did = replied with { Past = past.Shown(past.DrawnOn(replied.Text)) };
                    (turn.Limit, turn.StepsTaken) = (agentEvent.Limit, agentEvent.Steps);
                    _hooks?.Worked(turn.Plugin);
                    break;
                case StepEnded step:
                    _usage.Step(turn.Plugin, step.Usage);
                    Subagents?.Notify(turn.Plugin, turn.ConversationKey);
                    break;
                // Before it is told, so the sentence is on its way to the speech daemon while the words are on their way to the
                // reader. Speech is made only for someone to hear it: a reply nobody follows is not read aloud.
                case TextWritten written when turn.Followed:
                    spoken?.Take(written.Text);
                    break;
                case TextTakenBack:
                    spoken?.Discard();
                    break;
            }

            if (spoken is not null && did is TurnReplied last)
                ending = last;
            else if (did is not null)
                turn.Publish(did);

            if (agentEvent is { Kind: AgentEventKind.ToolResult, ToolPending: { } changed, ToolIsError: false })
                Changed(turn, agentEvent, changed);
            else if (did is TurnReplied { RecordId: > 0 })
                _events.Publish(
                    turn.Plugin, request.Person.Subject,
                    new ConversationUpdatedEvent { ConversationId = request.ConversationId, Change = ConversationChanges.Turn });
        }

        if (ending is not null)
        {
            await spoken!.FinishAsync();
            turn.Publish(ending);
            return;
        }

        // The loop ends every stream with a final or an error; this only covers one that did not.
        turn.Publish(new TurnFailed("assistant_failed", "The turn ended without a reply."));
    }

    // A change is shown in its turn and to every other surface of the person. How it is taken back is the agent's own record, and
    // never leaves the harness.
    private void Changed(HarnessTurn turn, AgentEvent result, Llm.Models.PendingConfirmation changed)
    {
        var confirmation = ConversationShapes.ConfirmationOf(changed)! with { Payload = null };
        turn.Publish(new ChangeMade(result.ToolCallId ?? "", confirmation));
        _events.Publish(
            turn.Plugin, turn.Request.Person.Subject,
            new ConfirmationPendingEvent { ConversationId = turn.Request.ConversationId, Confirmation = confirmation });
    }

    private static TurnEvent? EventOf(AgentEvent agentEvent) => agentEvent.Kind switch
    {
        AgentEventKind.Token => new TextWritten(agentEvent.Text ?? ""),
        AgentEventKind.TextReset => new TextTakenBack(agentEvent.StoppedBy is { } check ? ConversationShapes.HookOf(check) : null),
        AgentEventKind.Thinking => new ThoughtWritten(agentEvent.Text ?? ""),
        AgentEventKind.Compacting => new MakingRoom(agentEvent.Text ?? ""),
        AgentEventKind.StepEnded when agentEvent.Usage is not null => new StepEnded(UsageOf(agentEvent.Usage)!),
        AgentEventKind.ToolStart => new CallStarted(
            agentEvent.ToolCallId ?? "", agentEvent.ToolName?.Name ?? "", agentEvent.ToolArguments ?? default, agentEvent.ToolTitle, agentEvent.ToolKind),
        AgentEventKind.ToolResult when agentEvent.ToolIsError => new CallFailed(
            agentEvent.ToolCallId ?? "", agentEvent.ToolName?.Name ?? "", agentEvent.ToolSummary ?? "", agentEvent.ToolData, agentEvent.ToolDurationMs,
            agentEvent.ToolOutcome, agentEvent.ToolAllowedHere, agentEvent.ToolRefused,
            agentEvent.StoppedBy is { } hook ? ConversationShapes.HookOf(hook) : null),
        AgentEventKind.ToolResult => new CallSucceeded(
            agentEvent.ToolCallId ?? "", agentEvent.ToolName?.Name ?? "", agentEvent.ToolSummary ?? "", agentEvent.ToolData, agentEvent.ToolDurationMs,
            agentEvent.ToolOutcome, agentEvent.ToolAllowedHere),
        AgentEventKind.Final => new TurnReplied(
            agentEvent.Text ?? "", UsageOf(agentEvent.Usage), agentEvent.TurnId, agentEvent.Outcome switch
            {
                TurnOutcome.CapHit => "capHit",
                var other => other.ToString().ToLowerInvariant(),
            }),
        AgentEventKind.Gated => new TurnGated(agentEvent.Text ?? "", agentEvent.Items ?? []),
        AgentEventKind.Resumed => new TurnResumed(agentEvent.Count),
        AgentEventKind.Error => new TurnFailed("assistant_failed", agentEvent.ErrorMessage ?? "The assistant failed."),
        AgentEventKind.Interrupted => new TurnFailed("interrupted", agentEvent.ErrorMessage ?? "The turn was interrupted."),
        _ => null,
    };

    internal static TurnUsage? UsageOf(LlmUsage? usage) => usage is null
        ? null
        : new TurnUsage
        {
            PromptTokens = usage.PromptTokens,
            ResponseTokens = usage.ResponseTokens,
            UsedTokens = usage.UsedTokens,
            ContextWindow = usage.ContextWindow,
            RemainingTokens = usage.RemainingTokens,
            CachedTokens = usage.CachedTokens,
        };

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        foreach (var turn in _byId.Values)
        {
            // A turn the host stops is one nobody continues here: it stays resumable wherever the conversation goes on.
            turn.CancelAbandoned();
            turn.Dispose();
        }
    }
}
