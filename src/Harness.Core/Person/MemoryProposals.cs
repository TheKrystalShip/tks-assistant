using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// An entry's last day and its reminder. The person answers the day a reading proposed
/// (<see cref="MemoryRecord.ProposedDay"/>): accepted, on that day or another they choose, the entry holds until it; declined,
/// it stays as it was; either way the proposal is answered. The person may also end an entry today, which for a page
/// only settles its reminders. Whatever sets the last day,
/// the reminder follows it (<see cref="FollowAsync"/>): a day still ahead has one at <see cref="ReminderTime"/> the day before in
/// the person's zone, or at once when that has passed; today or no day has none. A reminder is a notice like any other, told by
/// the host's deliverer; it runs no model and opens no conversation.
/// </summary>
internal sealed class MemoryProposals(IMemoryStore memories, NoticeBook notices, TurnZone zones, TimeProvider clock)
{
    /// <summary>The time of the day before an entry's day that its reminder falls due.</summary>
    public static readonly TimeOnly ReminderTime = new(18, 0);

    /// <summary>
    /// Answers the proposal of <paramref name="key"/>: accepted, the entry holds until <paramref name="day"/>, or the proposed
    /// day when none is given.
    /// </summary>
    public async Task<Answer<MemoryRecord>> AnswerAsync(
        string plugin, string subject, string key, bool accept, DateOnly? day, CancellationToken cancellationToken)
    {
        if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { } entry)
            return Answer<MemoryRecord>.Refused(HarnessErrors.NotFound, "There is no such memory.");
        if (entry.ProposedDay is not { } proposed)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "The entry proposes no day; there is nothing to answer.");
        var until = day ?? proposed;
        if (accept && until < await TodayAsync(subject, cancellationToken))
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "That day has passed; choose today or a day ahead.");

        var answered = accept ? entry with { Until = until, ProposedDay = null } : entry with { ProposedDay = null };
        await memories.WriteAsync(subject, answered, cancellationToken);
        if (accept)
            await FollowAsync(plugin, subject, answered, cancellationToken);
        return Answer<MemoryRecord>.Of(answered);
    }

    /// <summary>Ends <paramref name="key"/> today: it holds until today, any proposal is answered, and no reminder is owed.</summary>
    public async Task<Answer<MemoryRecord>> EndTodayAsync(string plugin, string subject, string key, CancellationToken cancellationToken)
    {
        if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { } entry)
            return Answer<MemoryRecord>.Refused(HarnessErrors.NotFound, "There is no such memory.");
        // A page outlives what it reminded of: the cover is dealt with, and the thing is still theirs.
        if (entry.Page)
        {
            notices.SettleReminders(plugin, subject, key);
            return Answer<MemoryRecord>.Of(entry);
        }

        var ended = entry with { Until = await TodayAsync(subject, cancellationToken), ProposedDay = null };
        await memories.WriteAsync(subject, ended, cancellationToken);
        await FollowAsync(plugin, subject, ended, cancellationToken);
        return Answer<MemoryRecord>.Of(ended);
    }

    /// <summary>
    /// Makes the reminder of <paramref name="entry"/> follow its last day: one the day before a day still ahead, in place of any
    /// it had; none for today, a day past or no day.
    /// </summary>
    public async Task FollowAsync(string plugin, string subject, MemoryRecord entry, CancellationToken cancellationToken)
    {
        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        if (entry.Until is not { } day || day <= TodayIn(zone))
        {
            notices.SettleReminders(plugin, subject, entry.Key);
            return;
        }

        var local = day.AddDays(-1).ToDateTime(ReminderTime);
        notices.Remind(plugin, subject, new MemoryReminder
        {
            Key = entry.Key,
            Summary = entry.Summary,
            Day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }, new DateTimeOffset(local, zone.GetUtcOffset(local)));
    }

    private async Task<DateOnly> TodayAsync(string subject, CancellationToken cancellationToken) =>
        TodayIn(await zones.ResolveAsync(subject, null, cancellationToken));

    private DateOnly TodayIn(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
}
