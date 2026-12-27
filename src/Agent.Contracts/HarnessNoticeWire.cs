namespace TheKrystalShip.Agent.Contracts;

// What the harness owes a person: a notice for each ask that waits on them, each end of a run that has something to say and
// each reminder of a memory entry they asked for, kept until it is told or no longer needs telling. A deliverer (the front, or an app that embeds the harness) reads the
// notices that are due and records each as told. docs/harness-protocol.md is the prose (decision 0148).

/// <summary>The kinds of <see cref="Notice.Kind"/>.</summary>
public static class NoticeKinds
{
    /// <summary>An ask waits on the person; <see cref="Notice.Request"/> is the ask.</summary>
    public const string Ask = "ask";

    /// <summary>A run ended with something to say; <see cref="Notice.Outcome"/> says how.</summary>
    public const string TurnEnded = "turn-ended";

    /// <summary>A memory entry's day is near; <see cref="Notice.Reminder"/> names the entry.</summary>
    public const string Reminder = "reminder";
}

/// <summary>One thing the harness owes a person.</summary>
public sealed record Notice
{
    /// <summary>
    /// The notice's id: the ask's request id on an ask, the turn's id on an end, the harness's own on a reminder. What it is
    /// recorded told by.
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>The agent the notice is of.</summary>
    public string Agent { get; set; } = "";

    /// <summary>The person it is owed to.</summary>
    public string Subject { get; set; } = "";

    /// <summary>One of <see cref="NoticeKinds"/>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The plugin's id for the conversation the ask waits in, or the run ended in; empty on a reminder, which is of no conversation.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>The turn the ask waits in, or that ended; empty on a reminder.</summary>
    public string TurnId { get; set; } = "";

    /// <summary>The ask, on a notice of kind <see cref="NoticeKinds.Ask"/>.</summary>
    public PermissionRequest? Request { get; set; }

    /// <summary>One of <see cref="TurnEndOutcomes"/>, on a notice of kind <see cref="NoticeKinds.TurnEnded"/>.</summary>
    public string? Outcome { get; set; }

    /// <summary>What the run replied, on a notice of kind <see cref="NoticeKinds.TurnEnded"/>; absent when it ended without a reply.</summary>
    public string? Reply { get; set; }

    /// <summary>Why the run failed, in words for the person; absent when it did not, or nothing says why.</summary>
    public string? Failure { get; set; }

    /// <summary>The memory entry it reminds the person of, on a notice of kind <see cref="NoticeKinds.Reminder"/>.</summary>
    public MemoryReminder? Reminder { get; set; }

    /// <summary>When the harness made the notice.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// When it may be told: the end of the person's quiet hours, for what came inside them, and a reminder's time. Absent when
    /// it may be told as soon as it is made. A notice is due once this has passed.
    /// </summary>
    public DateTimeOffset? NotBefore { get; set; }
}

/// <summary>The memory entry a reminder is of, as it stood when the person accepted its day.</summary>
public sealed record MemoryReminder
{
    /// <summary>The entry's key, which opens it.</summary>
    public string Key { get; set; } = "";

    /// <summary>The entry's one line.</summary>
    public string Summary { get; set; } = "";

    /// <summary>The entry's day, <c>yyyy-MM-dd</c>: the day it holds until.</summary>
    public string Day { get; set; } = "";
}

/// <summary>The answer of <c>GET /people/{subject}/notices</c>: the person's notices that are due, oldest first.</summary>
public sealed record NoticeList
{
    public IReadOnlyList<Notice> Notices { get; set; } = [];
}

/// <summary>
/// <c>notice.due</c> — of a person: a notice became due, because it was made outside quiet hours or because
/// they ended. The deliverer reads <c>GET /people/{subject}/notices</c>.
/// </summary>
public sealed record NoticeDueEvent : PersonEvent
{
    public string NoticeId { get; set; } = "";

    /// <summary>One of <see cref="NoticeKinds"/>.</summary>
    public string Kind { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public string TurnId { get; set; } = "";
}
