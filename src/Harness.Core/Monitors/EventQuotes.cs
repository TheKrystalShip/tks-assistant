using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// What a wake of an event monitor says happened. One occurrence is quoted as the server reported it. Several are one quote,
/// since a surface shows a person the first of a wake's alone: oldest first, each with its time before what the server reported,
/// as many as a wake's quote has room for (<see cref="MonitorRecord.ResultChars"/>). One empty line parts two, and none has an
/// empty line of its own, so a surface can tell them apart. The rest are counted outside the quote (<see cref="EventWake.Unread"/>).
/// </summary>
internal static partial class EventQuotes
{
    private const string Between = "\n\n";

    /// <summary>The wake with <paramref name="events"/> after what it holds. Once one is only counted, those after it are too.</summary>
    public static EventWake Join(EventWake wake, IReadOnlyList<QuotedEvent> events, TimeZoneInfo zone)
    {
        var quoted = wake.Events.ToList();
        var full = wake.Unread is not null;
        var length = quoted.Sum(e => Shown(e, zone).Length + Between.Length);
        foreach (var one in events)
        {
            var next = one with { Data = MonitorBook.Cut(one.Data, MonitorRecord.ResultChars) };
            length += Shown(next, zone).Length;
            full |= quoted.Count > 0 && length > MonitorRecord.ResultChars;
            if (full)
                break;
            quoted.Add(next);
            length += Between.Length;
        }

        return wake with { Events = quoted, Count = wake.Count + events.Count, Last = events[^1].At > wake.Last ? events[^1].At : wake.Last };
    }

    /// <summary>Why the monitor fired, and what the wake quotes.</summary>
    public static (string Why, string Quoted) Of(EventWake wake, string name, TimeZoneInfo zone)
    {
        var first = wake.Events[0];
        return wake.Count == 1
            ? ($"the event {name} happened at {MonitorBook.Local(first.At, zone)}", first.Data)
            : ($"the event {name} happened {wake.Count} times from {MonitorBook.Local(first.At, zone)} to {MonitorBook.Local(wake.Last, zone)}",
                string.Join(Between, wake.Events.Select(e => Shown(e, zone))));
    }

    // Cut to what a wake quotes, so the first is quoted whatever its length.
    private static string Shown(QuotedEvent one, TimeZoneInfo zone) => MonitorBook.Cut(
        $"{MonitorBook.Local(one.At, zone)}: {EmptyLines().Replace(one.Data.ReplaceLineEndings("\n").Trim(), "\n")}", MonitorRecord.ResultChars);

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex EmptyLines();
}
