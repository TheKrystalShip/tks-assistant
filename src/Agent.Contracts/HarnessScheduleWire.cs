namespace TheKrystalShip.Agent.Contracts;

// Schedules, after OpenCode's: the model makes, lists and removes its conversation's own with schedule_create,
// schedule_list and schedule_remove; a schedule wakes its conversation, unattended, with its prompt as an inbox input.
// docs/harness-protocol.md is the prose.

/// <summary>A schedule of a conversation, as a surface shows it.</summary>
public sealed record ScheduleInfo
{
    public string Id { get; set; } = "";

    /// <summary>The plugin's id for the conversation it wakes.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>A short name a person reads: <c>Morning check</c>.</summary>
    public string Title { get; set; } = "";

    /// <summary>What a wake says to the assistant.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>When it fires, in words, in its time zone: <c>Every day at 8:00 AM</c>. A cron is never shown as one.</summary>
    public string When { get; set; } = "";

    /// <summary><c>once</c>, <c>every</c> or <c>cron</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The IANA time zone its times are read in.</summary>
    public string Zone { get; set; } = "";

    /// <summary>When it next fires; absent once it is over or removed.</summary>
    public DateTimeOffset? NextAt { get; set; }

    /// <summary>It wakes only when this check matches.</summary>
    public ScheduleCheckInfo? If { get; set; }

    /// <summary>It ends, without waking, once this check matches.</summary>
    public ScheduleCheckInfo? Until { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it was removed; absent while it stands.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary><c>person</c> or <c>assistant</c>; absent while it stands.</summary>
    public string? RemovedBy { get; set; }

    /// <summary>What came of its latest due times, oldest first; at most twenty.</summary>
    public IReadOnlyList<ScheduleRunInfo> Runs { get; set; } = [];
}

/// <summary>A schedule's check: the read tool it calls and what it waits for, in words.</summary>
public sealed record ScheduleCheckInfo
{
    public string Tool { get; set; } = "";

    /// <summary>How a person reads the check: <c>Sunday Factory has no players</c>.</summary>
    public string Says { get; set; } = "";
}

/// <summary>What came of one due time of a schedule.</summary>
public sealed record ScheduleRunInfo
{
    public DateTimeOffset Due { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>
    /// <c>woke</c>, <c>skipped</c> (its <c>if</c> did not match), <c>ended</c> (its <c>until</c> matched),
    /// <c>missed</c> (it fired late, when the harness could) or <c>failed</c>.
    /// </summary>
    public string Outcome { get; set; } = "";

    /// <summary>What a person reads of it: the check's result, why it failed, when it ran.</summary>
    public string? Detail { get; set; }
}

/// <summary>The answer of <c>GET /people/{subject}/schedules</c> and <c>GET /people/{subject}/conversations/{id}/schedules</c>.</summary>
public sealed record ScheduleList
{
    public IReadOnlyList<ScheduleInfo> Schedules { get; set; } = [];
}

/// <summary><c>schedules.updated</c> — on a person's event stream: a conversation's schedules changed or one fired.</summary>
public sealed record SchedulesUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.SchedulesUpdated;

    public string ConversationId { get; set; } = "";

    /// <summary>The conversation's schedules as they now stand, removed ones included.</summary>
    public IReadOnlyList<ScheduleInfo> Schedules { get; set; } = [];
}
