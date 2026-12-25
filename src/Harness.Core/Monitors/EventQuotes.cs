using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// What a wake of an event monitor says happened. One occurrence is quoted as the server reported it. Several are one quote,
/// oldest first, a line for each with its time, as far as a wake's quote reaches (<see cref="MonitorRecord.ResultChars"/>); the
/// rest are counted on its last line. One quote, since a surface shows a person the first of a wake's alone.
/// </summary>
internal static class EventQuotes
{
    // What the lines leave free for the count of the rest.
    private const int Room = MonitorRecord.ResultChars - 32;

    /// <summary>The wake with <paramref name="events"/> after what it holds. Once one is only counted, those after it are too.</summary>
    public static EventWake Join(EventWake wake, IReadOnlyList<QuotedEvent> events, TimeZoneInfo zone)
    {
        var quoted = wake.Events.ToList();
        var full = wake.Count > quoted.Count;
        var length = quoted.Sum(e => Line(e, zone).Length + 1);
        foreach (var one in events)
        {
            var next = one with { Data = MonitorBook.Cut(one.Data, MonitorRecord.ResultChars) };
            length += Line(next, zone).Length + 1;
            full |= quoted.Count > 0 && length > Room;
            if (full)
                break;
            quoted.Add(next);
        }

        return wake with { Events = quoted, Count = wake.Count + events.Count, Last = events[^1].At > wake.Last ? events[^1].At : wake.Last };
    }

    /// <summary>Why the monitor fired, and what the wake quotes.</summary>
    public static (string Why, string Quoted) Of(EventWake wake, string name, TimeZoneInfo zone)
    {
        var first = wake.Events[0];
        if (wake.Count == 1)
            return ($"the event {name} happened at {MonitorBook.Local(first.At, zone)}", first.Data);

        var lines = wake.Events.Select(e => MonitorBook.Cut(Line(e, zone), Room)).ToList();
        if (wake.Count > lines.Count)
            lines.Add($"and {wake.Count - lines.Count} more");
        return ($"the event {name} happened {wake.Count} times from {MonitorBook.Local(first.At, zone)} to {MonitorBook.Local(wake.Last, zone)}",
            string.Join('\n', lines));
    }

    private static string Line(QuotedEvent one, TimeZoneInfo zone) => $"{MonitorBook.Local(one.At, zone)}: {one.Data}";
}
