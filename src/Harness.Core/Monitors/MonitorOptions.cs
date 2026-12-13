namespace TheKrystalShip.Harness.Monitors;

/// <summary>The monitors' configuration. Bound from <c>Harness:Monitor</c>.</summary>
public sealed class MonitorOptions
{
    /// <summary>
    /// Whether the model is offered <c>monitor</c>. While it is, the schedule and event tools it stands in for
    /// (<c>cron_create</c>, <c>cron_list</c>, <c>cron_delete</c>, <c>event_subscribe</c>, <c>event_list</c>,
    /// <c>event_remove</c>) are denied in every profile and so not offered.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The shortest wait between two polls of a monitor. A host polls in seconds; an app whose process the system freezes
    /// between uses sets the shortest wait its alarms can keep.
    /// </summary>
    public TimeSpan MinimumPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two polls of a monitor, however long it has watched.</summary>
    public TimeSpan MaximumPoll { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a monitor of a tool watches when the model gives no <c>for</c>.</summary>
    public TimeSpan DefaultPollFor { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The longest <c>for</c> a monitor of a tool takes.</summary>
    public TimeSpan LongestPollFor { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a poll handed to its host is waited on before it is handed out again.</summary>
    public TimeSpan PollTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The most monitors one conversation keeps standing at once.</summary>
    public int MaxPerConversation { get; set; } = 10;

    /// <summary>The most monitors one person keeps standing at once under one agent.</summary>
    public int MaxPerPerson { get; set; } = 20;
}
