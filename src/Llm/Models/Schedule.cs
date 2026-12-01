using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>When a schedule fires, as <see cref="ScheduleSpec.Kind"/> names it.</summary>
public static class ScheduleKinds
{
    /// <summary>Once, at <see cref="ScheduleSpec.At"/>.</summary>
    public const string Once = "once";

    /// <summary>Every <see cref="ScheduleSpec.EverySeconds"/>, from <see cref="ScheduleSpec.At"/>.</summary>
    public const string Every = "every";

    /// <summary>On <see cref="ScheduleSpec.Cron"/>, read in <see cref="ScheduleSpec.Zone"/>.</summary>
    public const string Cron = "cron";
}

/// <summary>What came of a schedule's due time, as <see cref="ScheduleRun.Outcome"/> names it.</summary>
public static class ScheduleOutcomes
{
    /// <summary>Its wake was put in the conversation's inbox.</summary>
    public const string Woke = "woke";

    /// <summary>Its <c>if</c> check did not match, so nothing woke.</summary>
    public const string Skipped = "skipped";

    /// <summary>Its <c>until</c> check matched: the schedule is over and nothing woke.</summary>
    public const string Ended = "ended";

    /// <summary>The time passed while nothing could fire it; it fired when the harness could.</summary>
    public const string Missed = "missed";

    /// <summary>It could not fire: the reason is in <see cref="ScheduleRun.Detail"/>.</summary>
    public const string Failed = "failed";

    /// <summary>
    /// It is due and the person's grant has ended, so nothing can run as them. The due time is not spent: the schedule
    /// fires, late, once the person signs in again.
    /// </summary>
    public const string Suspended = "suspended";
}

/// <summary>
/// A check a schedule runs without the model before it wakes: a call of one of the profile's read tools and a pattern
/// its result text is matched against (a case-insensitive regular expression).
/// </summary>
/// <param name="Tool">The tool, one of the profile's read tools.</param>
/// <param name="Arguments">Its arguments, as the model wrote them.</param>
/// <param name="Matches">The pattern.</param>
/// <param name="Says">How a person reads the check: <c>Sunday Factory has no players</c>.</param>
public sealed record ScheduleCheck(string Tool, JsonElement Arguments, string Matches, string Says);

/// <summary>
/// A schedule of a conversation: it wakes the conversation with <see cref="Prompt"/>, unattended, at the times its kind
/// says. It is an entry of its conversation that never changes, so it travels with the conversation.
/// </summary>
/// <param name="Id">Its id, unique in the conversation.</param>
/// <param name="Title">A short name a person reads: <c>Morning check</c>.</param>
/// <param name="Prompt">What the wake says to the assistant.</param>
/// <param name="Kind">One of <see cref="ScheduleKinds"/>.</param>
/// <param name="At">The first time it is due; for <see cref="ScheduleKinds.Cron"/>, when it was made.</param>
/// <param name="EverySeconds">The interval of <see cref="ScheduleKinds.Every"/>.</param>
/// <param name="Cron">The five-field cron of <see cref="ScheduleKinds.Cron"/>.</param>
/// <param name="Zone">The IANA time zone its times of day are read in: the person's when it was made.</param>
/// <param name="If">Wakes only when this check matches.</param>
/// <param name="Until">Ends, without waking, once this check matches.</param>
/// <param name="Subject">The person whose conversation it is; its wakes run as them.</param>
/// <param name="DisplayName">Their name, for the wake's turn.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record ScheduleSpec(
    string Id, string Title, string Prompt, string Kind, DateTimeOffset At, int? EverySeconds, string? Cron, string Zone,
    ScheduleCheck? If, ScheduleCheck? Until, string Subject, string DisplayName, DateTimeOffset CreatedAt);

/// <summary>What came of one due time of a schedule.</summary>
/// <param name="ScheduleId">The schedule.</param>
/// <param name="Due">The time it was due.</param>
/// <param name="At">When it was handled.</param>
/// <param name="Outcome">One of <see cref="ScheduleOutcomes"/>.</param>
/// <param name="Detail">What a person reads of it: the check's words, the reason it failed.</param>
public sealed record ScheduleRun(string ScheduleId, DateTimeOffset Due, DateTimeOffset At, string Outcome, string? Detail);

/// <summary>A schedule as it stands: its spec, whether it was removed, and what came of its due times, oldest first.</summary>
/// <param name="Plugin">The plugin its conversation belongs to.</param>
/// <param name="ConversationKey">Its conversation's store key.</param>
/// <param name="Spec">What it is.</param>
/// <param name="RemovedAt">When it was removed; null while it stands.</param>
/// <param name="RemovedBy"><c>person</c> or <c>assistant</c>; null while it stands.</param>
/// <param name="Runs">What came of its due times, oldest first.</param>
public sealed record ScheduleState(
    string Plugin, string ConversationKey, ScheduleSpec Spec, DateTimeOffset? RemovedAt, string? RemovedBy,
    IReadOnlyList<ScheduleRun> Runs);
