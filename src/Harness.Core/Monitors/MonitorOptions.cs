namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// How the monitors run. Bound from <c>Harness:Monitor</c>. Whether the model is offered <c>monitor</c> is a tool switch
/// (<see cref="Profiles.ToolSwitches"/>).
/// </summary>
public sealed class MonitorOptions
{
    /// <summary>
    /// The shortest wait between two polls of a monitor. A host polls in seconds; an app whose process the system freezes
    /// between uses sets the shortest wait its alarms can keep.
    /// </summary>
    public TimeSpan MinimumPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two polls of a monitor, however long it has watched.</summary>
    public TimeSpan MaximumPoll { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a monitor of a tool watches when the model gives no <c>for</c>.</summary>
    public TimeSpan DefaultPollFor { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// The longest <c>for</c> a monitor of a tool takes, and how long one that waits for one event watches when the model gives
    /// none: the wake that says it ran out always comes.
    /// </summary>
    public TimeSpan LongestPollFor { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a poll handed to its host is waited on before it is handed out again.</summary>
    public TimeSpan PollTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The most monitors one conversation keeps standing at once.</summary>
    public int MaxPerConversation { get; set; } = 10;

    /// <summary>The most monitors one person keeps standing at once under one agent.</summary>
    public int MaxPerPerson { get; set; } = 20;

    /// <summary>
    /// Whether a wake at a time does what the person asked to be done then, and does not only tell them. For an agent whose person said
    /// that it may act by itself on what they asked for in advance.
    /// </summary>
    public bool Acts { get; set; }

    /// <summary>
    /// The most pieces of work, begun by the agent's tools, followed for one person at once under one agent. They count toward no
    /// limit of the monitors.
    /// </summary>
    public int MaxWorkPerPerson { get; set; } = 20;
}
