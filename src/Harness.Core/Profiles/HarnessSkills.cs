using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Events;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>
/// The skills the harness offers every profile beside its own: <c>cron</c>, whose tools are the schedule tools and, for
/// an agent that offers event types, the event tools. They are deferred base tools, reached through the skill as a
/// profile's deferred tool is reached through the skill that lists it (<see cref="DeferredTools"/>): declared while the
/// deferred tools fit the window's share, bridged past it.
/// </summary>
/// <remarks>
/// A tool the profile's rules deny over every pattern is not among the skill's, and a profile left with none of them has
/// no <c>cron</c>. The name is reserved (<see cref="ReservedSkillNames"/>), so an agent's own skill never takes it.
/// </remarks>
public static class HarnessSkills
{
    /// <summary>The name of the skill of the assistant's own scheduled jobs and the events it watches.</summary>
    public const string Cron = ReservedSkillNames.Cron;

    /// <summary>The tools of <c>cron</c> for <paramref name="profile"/>, in the order they are offered; empty when it has none.</summary>
    public static IReadOnlyList<LlmToolDefinition> CronTools(PluginProfile profile)
    {
        List<LlmToolDefinition> tools = [ScheduleTools.CreateDefinition, ScheduleTools.ListDefinition, ScheduleTools.DeleteDefinition];
        if (profile.Events is { Count: > 0 } events)
            tools.AddRange(EventTools.For(events));
        return
        [
            .. tools.Where(t => PermissionRules.Evaluate(t.Name, [], profile.Permissions).Effect != PermissionActions.Deny),
        ];
    }

    /// <summary>
    /// <c>write_knowledge</c>, which writes drafts into the agent's knowledge, when one of the profile's own skills lists it
    /// among its allowed tools; empty otherwise. It is deferred like the cron tools, and whether the person may write is
    /// decided when it is called.
    /// </summary>
    public static IReadOnlyList<LlmToolDefinition> KnowledgeTools(PluginProfile profile) => Listed(profile, WriteKnowledgeTool.Definition);

    private static IReadOnlyList<LlmToolDefinition> Listed(PluginProfile profile, LlmToolDefinition tool) =>
        profile.Skills.Any(skill => skill.AllowedTools?.Contains(tool.Name, StringComparer.Ordinal) == true)
        && PermissionRules.Evaluate(tool.Name, [], profile.Permissions).Effect != PermissionActions.Deny
            ? [tool]
            : [];

    /// <summary>The tools of the harness's own that are deferred for <paramref name="profile"/>: the cron skill's and the knowledge tool.</summary>
    public static IReadOnlyList<LlmToolDefinition> DeferredBaseTools(PluginProfile profile) =>
        [.. CronTools(profile), .. KnowledgeTools(profile)];

    /// <summary>The skill <c>cron</c> for <paramref name="profile"/>, listing its tools; null when none of them remain.</summary>
    public static ProfileSkill? CronFor(PluginProfile profile)
    {
        var tools = CronTools(profile);
        if (tools.Count == 0)
            return null;

        var events = tools.Any(t => EventTools.Handles(t.Tool));
        return new ProfileSkill
        {
            Name = Cron,
            Description = events
                ? "The assistant's own scheduled jobs and the events it watches: making the assistant itself run a request "
                  + "later or again, listing and removing those jobs, and subscribing to events."
                : "The assistant's own scheduled jobs: making the assistant itself run a request later or again, and listing "
                  + "and removing those jobs.",
            Body = string.Join('\n', tools.Select(t => $"- {t.Name}: {Purpose(t.Name)}")),
            AllowedTools = [.. tools.Select(t => t.Name)],
        };
    }

    /// <summary>The skills the model is offered for <paramref name="profile"/>: its own, then the harness's.</summary>
    public static IReadOnlyList<ProfileSkill> SkillsOf(PluginProfile profile) =>
        CronFor(profile) is { } cron ? [.. profile.Skills, cron] : profile.Skills;

    /// <summary>
    /// Every deferred tool of <paramref name="profile"/> as the lookup and the skills read them: the profile's own, then
    /// the harness's skills' tools.
    /// </summary>
    public static IReadOnlyList<ProfileTool> DeferredOf(PluginProfile profile) =>
    [
        .. profile.Tools.Where(t => t.Deferred),
        .. DeferredBaseTools(profile).Select(t => new ProfileTool
        {
            Name = t.Name,
            Description = t.Description,
            Parameters = t.ParametersSchema,
            Class = t.Kind ?? ToolClasses.Read,
            Title = t.Title,
            Deferred = true,
        }),
    ];

    private static string Purpose(string tool) => tool switch
    {
        ScheduleTools.Create => "run a request yourself later, once or again.",
        ScheduleTools.List => "list your scheduled jobs.",
        ScheduleTools.Delete => "delete one of your scheduled jobs.",
        EventTools.Subscribe => "be woken when something happens here.",
        EventTools.List => "list the events you watch.",
        EventTools.Remove => "stop watching an event.",
        _ => "",
    };
}
