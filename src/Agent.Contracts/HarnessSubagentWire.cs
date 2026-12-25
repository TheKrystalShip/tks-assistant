namespace TheKrystalShip.Agent.Contracts;

// Sub-agents, after OpenCode's: the model starts one with the subagent tool, which returns at once. A sub-agent is a
// conversation of the same person and agent, linked to its parent; its first input is its task, and each time its run
// goes idle the parent's inbox gains a report. docs/harness-protocol.md is the prose.

/// <summary>The states of <see cref="SubagentInfo.State"/>.</summary>
public static class SubagentStates
{
    /// <summary>Its run is going, or its task or a follow-up waits to start.</summary>
    public const string Working = "working";

    /// <summary>A call of its run asks the person, and waits (<see cref="SubagentInfo.Ask"/>).</summary>
    public const string Waiting = "waiting";

    /// <summary>It went idle with an answer, which its parent has been sent.</summary>
    public const string Reported = "reported";

    /// <summary>
    /// A limit ended its run before the work was done (<see cref="SubagentInfo.Limit"/>); what it had written was sent to
    /// its parent, and a follow-up goes on with the work.
    /// </summary>
    public const string Partial = "partial";

    /// <summary>Its run failed; <see cref="SubagentInfo.Reason"/> says why.</summary>
    public const string Failed = "failed";

    /// <summary>Its run was stopped, by the person or with its parent's.</summary>
    public const string Stopped = "stopped";
}

/// <summary>The limits that end a sub-agent's run before its work is done, as <see cref="SubagentInfo.Limit"/> names them.</summary>
public static class SubagentLimits
{
    /// <summary>It took the most steps a run may take (<see cref="SubagentInfo.MaxSteps"/>).</summary>
    public const string Steps = "steps";

    /// <summary>The loop guard ended it: it went on repeating itself.</summary>
    public const string LoopGuard = "loop-guard";
}

/// <summary>A sub-agent of a conversation, as a surface draws its card, its row in the list and its own conversation.</summary>
public sealed record SubagentInfo
{
    /// <summary>The sub-agent's conversation id: the <c>sessionID</c> the model follows it up by.</summary>
    public string Id { get; set; } = "";

    /// <summary>The conversation that started it.</summary>
    public string ParentId { get; set; } = "";

    /// <summary>The parent's title, on a sub-agent's own history; absent elsewhere.</summary>
    public string? ParentTitle { get; set; }

    /// <summary>A short label of the task the model gave: <c>Backups</c>. The sub-agent's conversation is titled by it.</summary>
    public string Description { get; set; } = "";

    /// <summary>The task as the model wrote it, on a sub-agent's own history; absent elsewhere.</summary>
    public string? Prompt { get; set; }

    /// <summary>One of <see cref="SubagentStates"/>.</summary>
    public string State { get; set; } = "";

    /// <summary>The step its run is on, while it works or waits.</summary>
    public int? Step { get; set; }

    /// <summary>The most steps a run may take: the agent's <c>steps</c>.</summary>
    public int? MaxSteps { get; set; }

    /// <summary>True while it works again after a report or a stop: a follow-up woke it.</summary>
    public bool? FollowUp { get; set; }

    /// <summary>The turn of its running call, which answers <see cref="Ask"/> on the turn's reply route.</summary>
    public string? TurnId { get; set; }

    /// <summary>
    /// The ask a call of its run waits on, while <see cref="State"/> is <c>waiting</c>. It is answered on
    /// <see cref="HarnessRoutes.PermissionReply"/> from the parent's chat or the sub-agent's own; either closes both.
    /// </summary>
    public PermissionRequest? Ask { get; set; }

    /// <summary>Why it failed, on <c>failed</c>.</summary>
    public string? Reason { get; set; }

    /// <summary>Which limit ended its run, on <c>partial</c>: one of <see cref="SubagentLimits"/>.</summary>
    public string? Limit { get; set; }

    /// <summary>How many steps its run took, on <c>partial</c> with the limit <see cref="SubagentLimits.Steps"/>.</summary>
    public int? Steps { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it last went idle and reported its answer, or the part of it that it had.</summary>
    public DateTimeOffset? ReportedAt { get; set; }

    /// <summary>When it was stopped, on <c>stopped</c>.</summary>
    public DateTimeOffset? StoppedAt { get; set; }

    /// <summary>Whether the parent was told of the stop: true when the person stopped the sub-agent alone, absent when it was stopped with its parent's turn.</summary>
    public bool? ParentTold { get; set; }

    /// <summary>True when the run that started it was nobody's: a monitor's wake.</summary>
    public bool? Unattended { get; set; }

    /// <summary>On the card of a follow-up call: what the model asked it again. Absent elsewhere.</summary>
    public string? Asked { get; set; }
}

/// <summary>A conversation's sub-agents.</summary>
public sealed record SubagentList
{
    public IReadOnlyList<SubagentInfo> Subagents { get; set; } = [];
}

/// <summary>
/// <c>subagents.updated</c> — on a person's event stream: one of a conversation's sub-agents started, took a step, asked,
/// was answered, went idle or was stopped. It carries the conversation's sub-agents as they now stand.
/// </summary>
public sealed record SubagentsUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.SubagentsUpdated;

    /// <summary>The parent conversation.</summary>
    public string ConversationId { get; set; } = "";

    public IReadOnlyList<SubagentInfo> Subagents { get; set; } = [];
}
