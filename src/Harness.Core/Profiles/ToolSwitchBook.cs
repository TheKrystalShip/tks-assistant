using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>What switching a tool came to.</summary>
public enum ToolSwitchOutcome
{
    /// <summary>The switch is kept and the agent's profile registered again with it.</summary>
    Switched,

    /// <summary>The agent has registered no profile.</summary>
    NoProfile,

    /// <summary>The agent's model is never offered a tool of that name.</summary>
    UnknownTool,

    /// <summary>The tool is one the loop stands on, which is never switched off.</summary>
    Fixed,
}

/// <summary>
/// The operators' view of an agent's tools: every tool its model may be offered, with the switch of each, and switching
/// one. A switch registers the agent's profile again (<see cref="ProfileRegistry.Given"/>), so it takes effect from each
/// conversation's next turn with nothing restarted; a turn already running keeps the tools it started with.
/// </summary>
public sealed class ToolSwitchBook(
    ProfileRegistry registry, ToolSwitches switches, BaseToolCatalog baseTools, LocalHarness harness,
    IConversationStore conversations, IMonitorStore monitors, IEventStore events, TimeProvider clock)
{
    /// <summary>Every tool <paramref name="plugin"/>'s model may be offered, with its switch; null when it has registered no profile.</summary>
    public async Task<ToolSwitchList?> ListAsync(string plugin, CancellationToken cancellationToken)
    {
        if (registry.Given(plugin) is not { } given)
            return null;

        var tools = new List<ToolSwitchInfo>();
        foreach (var tool in baseTools.For(given))
            tools.Add(await InfoOfAsync(
                plugin, tool.Name, tool.Description,
                MonitorTool.Replaces.Contains(tool.Name) ? ToolGroups.Schedules : ToolGroups.Assistant, cancellationToken));
        foreach (var tool in given.Tools)
            tools.Add(await InfoOfAsync(plugin, tool.Name, tool.Description, ToolGroups.Agent, cancellationToken));
        return new ToolSwitchList { Tools = tools };
    }

    /// <summary>
    /// Switches <paramref name="tool"/> of <paramref name="plugin"/> on or off for every conversation, as the operator
    /// <paramref name="by"/>, and registers the agent's profile again with it.
    /// </summary>
    public async Task<ToolSwitchOutcome> SetAsync(string plugin, string tool, bool on, string by, CancellationToken cancellationToken)
    {
        if (registry.Given(plugin) is not { } given)
            return ToolSwitchOutcome.NoProfile;
        if (!baseTools.For(given).Any(t => t.Name == tool) && !given.Tools.Any(t => t.Name == tool))
            return ToolSwitchOutcome.UnknownTool;
        if (ToolSwitches.Fixed.Contains(tool))
            return ToolSwitchOutcome.Fixed;

        switches.Set(new ToolSwitchRecord(plugin, tool, on, by, clock.GetUtcNow()));
        await harness.RegisterProfileAsync(plugin, given, cancellationToken);
        return ToolSwitchOutcome.Switched;
    }

    private async Task<ToolSwitchInfo> InfoOfAsync(string plugin, string name, string description, string group, CancellationToken cancellationToken)
    {
        var set = switches.Of(plugin, name);
        return new ToolSwitchInfo
        {
            Name = name,
            Description = description,
            Group = group,
            On = switches.IsOn(plugin, name),
            Switchable = !ToolSwitches.Fixed.Contains(name),
            By = set?.By,
            At = set?.At,
            Standing = await StandingAsync(plugin, name, cancellationToken),
        };
    }

    // How much of what the tool makes stands for the agent now, everyone's: the monitors still watching, the schedules still
    // due, the subscriptions not removed.
    private async Task<int?> StandingAsync(string plugin, string tool, CancellationToken cancellationToken) => tool switch
    {
        MonitorTool.Name => (await monitors.ListAsync(plugin, null, cancellationToken)).Count(m => m.EndedAt is null),
        ScheduleTools.Create => (await conversations.ListSchedulesAsync(plugin, null, cancellationToken)).Count(s => ScheduleTimes.NextDue(s) is not null),
        Events.EventTools.Subscribe => (await events.ListAsync(plugin, null, cancellationToken)).Count(s => s.RemovedAt is null),
        _ => null,
    };
}
