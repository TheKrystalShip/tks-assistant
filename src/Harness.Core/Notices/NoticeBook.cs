using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Notices;

/// <summary>
/// What the harness owes the people it serves (decision 0148): a notice for each ask that waits on a person, for each end
/// of a run that has something to say, and for each reminder of a memory entry the person asked for. A notice stands until
/// a deliverer records it told, or until it no longer needs telling: the ask is answered or lapses, the person opens its
/// conversation, or the entry a reminder is of is forgotten. It carries the time it may be told, the end of the person's
/// quiet hours for what came inside them or a reminder's time, and who follows the person is told when it becomes due. The
/// harness tells nothing itself; a deliverer, the front or an app that embeds the harness, reads what is due and says which
/// it told.
/// </summary>
internal sealed class NoticeBook
{
    private readonly NoticeStore _store;
    private readonly PersonEvents _events;
    private readonly TimeProvider _clock;
    private readonly ILogger<NoticeBook> _logger;

    public NoticeBook(NoticeStore store, PersonEvents events, TimeProvider clock, ILogger<NoticeBook> logger)
    {
        _store = store;
        _events = events;
        _clock = clock;
        _logger = logger;

        // The turns that put the asks standing in the store ended with the process that ran them: nobody can answer them.
        Keep(() => _store.SettleAsks(_clock.GetUtcNow()));
    }

    /// <summary>Raised when a notice is made with a time ahead, so the clock looks again at when the next one is due.</summary>
    internal event Action? Changed;

    /// <summary>Raised, with the agent and the person, when a notice is announced as due: the same fact those who follow the person are told.</summary>
    internal event Action<string, string, NoticeDueEvent>? Announced;

    /// <summary>The harness put <paramref name="request"/> to the person, in a turn of <paramref name="conversationId"/>.</summary>
    public void Asked(
        string plugin, string subject, string conversationId, string turnId, PermissionRequest request, DateTimeOffset? notBefore) =>
        Add(new Notice
        {
            Id = request.RequestId,
            Agent = plugin,
            Subject = subject,
            Kind = NoticeKinds.Ask,
            ConversationId = conversationId,
            TurnId = turnId,
            Request = request,
        }, notBefore);

    // What a notice keeps of a reply: more than a notification shows, and less than a long answer.
    private const int MostReply = 4000;

    /// <summary>A run ended with something to say.</summary>
    public void TurnEnded(HarnessTurn turn, string outcome, DateTimeOffset? notBefore) => TurnEnded(
        turn.Plugin, turn.Request.Person.Subject, turn.Request.ConversationId, turn.Id, outcome, notBefore, turn.FinalText, turn.FailedWith);

    internal void TurnEnded(
        string plugin, string subject, string conversationId, string turnId, string outcome, DateTimeOffset? notBefore, string? reply = null,
        string? failure = null) =>
        Add(new Notice
        {
            Id = turnId,
            Agent = plugin,
            Subject = subject,
            Kind = NoticeKinds.TurnEnded,
            ConversationId = conversationId,
            TurnId = turnId,
            Outcome = outcome,
            Reply = reply is { Length: > 0 } text ? text.Length > MostReply ? text[..MostReply] : text : null,
            Failure = failure,
        }, notBefore);

    /// <summary>
    /// The person asked to be reminded of the memory entry <paramref name="reminder"/> names, at <paramref name="at"/>, or at once
    /// when that has passed. A reminder the entry had that was not yet told gives way to this one.
    /// </summary>
    public void Remind(string plugin, string subject, MemoryReminder reminder, DateTimeOffset at)
    {
        SettleReminders(plugin, subject, reminder.Key);
        RemindToo(plugin, subject, reminder, at);
    }

    /// <summary>
    /// Reminds the person of the entry <paramref name="reminder"/> names at <paramref name="at"/>, beside what they are reminded of it
    /// already: a page may hold several things that end, each on its day. The same day is told once.
    /// </summary>
    public void RemindToo(string plugin, string subject, MemoryReminder reminder, DateTimeOffset at)
    {
        if (_store.Standing(plugin, subject, NoticeKinds.Reminder).Any(n => n.Reminder?.Key == reminder.Key && n.Reminder.Day == reminder.Day))
            return;
        Add(new Notice
        {
            Id = "reminder_" + Guid.NewGuid().ToString("N"),
            Agent = plugin,
            Subject = subject,
            Kind = NoticeKinds.Reminder,
            Reminder = reminder,
        }, at);
    }

    /// <summary>
    /// Settles the reminders of the memory entry <paramref name="key"/> that were not told: the entry was forgotten, or is
    /// reminded of anew.
    /// </summary>
    public void SettleReminders(string plugin, string subject, string key) => Keep(() =>
    {
        var now = _clock.GetUtcNow();
        foreach (var notice in _store.Standing(plugin, subject, NoticeKinds.Reminder))
        {
            if (string.Equals(notice.Reminder?.Key, key, StringComparison.Ordinal))
                _store.SettleOne(plugin, notice.Id, now);
        }
    });

    /// <summary>The ask <paramref name="requestId"/> was answered, or lapsed with its turn: it needs no telling.</summary>
    public void AskSettled(string plugin, string requestId) => Keep(() => _store.SettleOne(plugin, requestId, _clock.GetUtcNow()));

    /// <summary>
    /// The person opened the conversation: what they were owed there they have now seen. A read of its history, or a turn they
    /// start in it, is opening it.
    /// </summary>
    public void Opened(string plugin, string subject, string conversationId) =>
        Keep(() => _store.SettleConversation(plugin, subject, conversationId, _clock.GetUtcNow()));

    /// <summary>The person's notices that are due now, oldest first.</summary>
    public IReadOnlyList<Notice> Due(string plugin, string subject) => _store.Due(plugin, subject, _clock.GetUtcNow());

    /// <summary>Records the notice as told; false when the person has no such notice.</summary>
    public bool Told(string plugin, string subject, string noticeId) =>
        _store.Told(plugin, subject, noticeId, _clock.GetUtcNow());

    /// <summary>
    /// Tells who follows the person that each notice that has become due since the last pass is due, and answers when the
    /// next one that is not yet due will be; null when there is none. The harness's clock calls it at that time.
    /// </summary>
    public DateTimeOffset? PublishDue(DateTimeOffset now)
    {
        foreach (var notice in _store.TakeUnannounced(now))
            Announce(notice);
        return _store.NextDue();
    }

    // Keeping a notice never fails the turn it is about: a store that cannot be written costs the notice, and says so.
    private void Keep(Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(ex, "Could not keep what the harness owes a person");
        }
    }

    private void Add(Notice notice, DateTimeOffset? notBefore) => Keep(() => Store(notice, notBefore));

    private void Store(Notice notice, DateTimeOffset? notBefore)
    {
        var now = _clock.GetUtcNow();
        notice.CreatedAt = now;
        notice.NotBefore = notBefore is { } at && at > now ? at : null;
        var due = notice.NotBefore is null;
        if (!_store.Add(notice, announced: due))
            return;

        if (due)
            Announce(notice);
        else
            Changed?.Invoke();
        _logger.LogDebug("Owes {Subject} a {Kind} notice {Notice}, due {Due}", notice.Subject, notice.Kind, notice.Id, notice.NotBefore);
    }

    private void Announce(Notice notice)
    {
        var due = new NoticeDueEvent
        {
            NoticeId = notice.Id,
            Kind = notice.Kind,
            ConversationId = notice.ConversationId,
            TurnId = notice.TurnId,
        };
        _events.Publish(notice.Agent, notice.Subject, due);
        Announced?.Invoke(notice.Agent, notice.Subject, due);
    }
}
