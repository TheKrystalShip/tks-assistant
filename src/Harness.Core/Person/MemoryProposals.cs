using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The person's answer to the day a reading proposed (<see cref="MemoryRecord.ProposedDay"/>). Accepted, the entry holds until
/// that day and a reminder of it falls due the day before at <see cref="ReminderTime"/> in the person's zone, or at once when
/// that has passed; declined, the entry stays as it was. Either way the proposal is answered. A reminder is a notice like any
/// other, told by the host's deliverer; it runs no model and opens no conversation.
/// </summary>
internal sealed class MemoryProposals(IMemoryStore memories, NoticeBook notices, TurnZone zones, TimeProvider clock)
{
    /// <summary>The time of the day before an entry's day that its reminder falls due.</summary>
    public static readonly TimeOnly ReminderTime = new(18, 0);

    public async Task<Answer<MemoryRecord>> AnswerAsync(
        string plugin, string subject, string key, bool accept, CancellationToken cancellationToken)
    {
        if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { } entry)
            return Answer<MemoryRecord>.Refused(HarnessErrors.NotFound, "There is no such memory.");
        if (entry.ProposedDay is not { } day)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "The entry proposes no day; there is nothing to answer.");

        var answered = accept ? entry with { Until = day, ProposedDay = null } : entry with { ProposedDay = null };
        await memories.WriteAsync(subject, answered, cancellationToken);
        if (accept && await ReminderAtAsync(subject, day, cancellationToken) is { } at)
        {
            notices.Remind(plugin, subject, new MemoryReminder
            {
                Key = entry.Key,
                Summary = entry.Summary,
                Day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }, at);
        }

        return Answer<MemoryRecord>.Of(answered);
    }

    // The day before the entry's day at the reminder's time, in the person's zone; null when the day itself has passed.
    private async Task<DateTimeOffset?> ReminderAtAsync(string subject, DateOnly day, CancellationToken cancellationToken)
    {
        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        if (day < today)
            return null;

        var local = day.AddDays(-1).ToDateTime(ReminderTime);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
