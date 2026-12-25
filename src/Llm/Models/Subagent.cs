namespace TheKrystalShip.Llm.Models;

/// <summary>How a sub-agent's run ended, as <see cref="SubagentReport.State"/> names it.</summary>
public static class SubagentReportStates
{
    /// <summary>It went idle with a final answer, or none.</summary>
    public const string Completed = "completed";

    /// <summary>A limit ended its run before the work was done (<see cref="SubagentReport.Limit"/>).</summary>
    public const string Partial = "partial";

    /// <summary>Its run failed.</summary>
    public const string Failed = "failed";

    /// <summary>Its run was stopped.</summary>
    public const string Stopped = "stopped";
}

/// <summary>
/// A sub-agent of a conversation: a conversation of the same person and agent that the assistant of its parent started with
/// <c>subagent</c>. It is an entry of the parent that never changes.
/// </summary>
/// <param name="ChildKey">The sub-agent's conversation, as the store keys it.</param>
/// <param name="Description">The short label the model gave the task.</param>
/// <param name="Prompt">The task, as the model wrote it.</param>
/// <param name="Attended">Whether a person followed the run that started it; its runs and its reports are attended as that was.</param>
/// <param name="ProfileHash">The profile of the run that started it, which its turns run under.</param>
/// <param name="Subject">The person whose conversation it is.</param>
/// <param name="DisplayName">Their name, for its turns.</param>
/// <param name="Zone">Their time zone.</param>
/// <param name="CreatedAt">When it was started.</param>
public sealed record SubagentSpec(
    string ChildKey, string Description, string Prompt, bool Attended, string ProfileHash, string Subject, string DisplayName,
    string Zone, DateTimeOffset CreatedAt);

/// <summary>A sub-agent with the conversation that holds it.</summary>
public sealed record SubagentLink(string ParentKey, SubagentSpec Spec);

/// <summary>
/// One time a sub-agent's run ended: it went idle (<see cref="SubagentReportStates.Completed"/>), was cut short by a limit,
/// failed, or was stopped.
/// </summary>
/// <param name="State">One of <see cref="SubagentReportStates"/>.</param>
/// <param name="At">When.</param>
/// <param name="ThroughRecordId">The newest turn record of the sub-agent the report covers; what the person wrote after it is for the next one.</param>
/// <param name="Reason">What a failure or a stop said.</param>
/// <param name="ParentTold">Whether the parent's inbox was sent a report; false on a stop that came with the parent's own.</param>
/// <param name="Limit">On <see cref="SubagentReportStates.Partial"/>, which limit ended the run: one of <see cref="TurnLimits"/>.</param>
/// <param name="Steps">With the limit <see cref="TurnLimits.Steps"/>, how many steps the run took.</param>
public sealed record SubagentReport(
    string State, DateTimeOffset At, long ThroughRecordId, string? Reason, bool ParentTold, string? Limit = null,
    int? Steps = null);
