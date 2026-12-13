using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>The defaults of the operators' tool switches. Bound from <c>Harness:Tools</c>.</summary>
public sealed class ToolSwitchOptions
{
    /// <summary>
    /// Whether a tool is offered when no operator has switched it for an agent, by the tool's name; a tool not named here is
    /// on. <c>monitor</c> is off unless the host or an operator turns it on.
    /// </summary>
    public Dictionary<string, bool> Defaults { get; set; } = new(StringComparer.Ordinal) { [Monitors.MonitorTool.Name] = false };
}

/// <summary>
/// Which of an agent's tools are offered: the operators' switches, kept in <see cref="IToolSwitchStore"/>, over the host's
/// defaults (<see cref="ToolSwitchOptions"/>). The registry applies them to every profile it registers
/// (<see cref="Apply"/>): a tool that is off leaves the model's list in every conversation of that agent.
/// </summary>
public sealed class ToolSwitches
{
    /// <summary>The tools the loop itself stands on, which are never switched off.</summary>
    public static IReadOnlySet<string> Fixed { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        BaseTools.Question, Llm.Conversation.ModelContextProjection.SkillTool.Name, BaseTools.ToolSearch, BaseTools.ToolCall,
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Tool), ToolSwitchRecord> _set = [];
    private readonly IReadOnlyDictionary<string, bool> _defaults;
    private readonly IToolSwitchStore? _store;

    public ToolSwitches(IOptions<HarnessOptions> options, IToolSwitchStore? store = null)
    {
        _defaults = new Dictionary<string, bool>(options.Value.Tools.Defaults, StringComparer.Ordinal);
        _store = store;
        foreach (var kept in store?.All() ?? [])
            _set[(kept.Plugin, kept.Tool)] = kept;
    }

    /// <summary>Whether <paramref name="tool"/> is offered to <paramref name="plugin"/>'s model.</summary>
    public bool IsOn(string plugin, string tool)
    {
        if (Fixed.Contains(tool))
            return true;
        lock (_gate)
            return _set.TryGetValue((plugin, tool), out var set) ? set.On : _defaults.GetValueOrDefault(tool, true);
    }

    /// <summary>The operator's switch of <paramref name="tool"/> for <paramref name="plugin"/>; null while it stands at the default.</summary>
    public ToolSwitchRecord? Of(string plugin, string tool)
    {
        lock (_gate)
            return _set.GetValueOrDefault((plugin, tool));
    }

    /// <summary>Keeps an operator's switch. The caller registers the agent's profile again for it to take effect.</summary>
    /// <exception cref="ArgumentException"><paramref name="tool"/> is one of <see cref="Fixed"/>.</exception>
    public void Set(ToolSwitchRecord toolSwitch)
    {
        if (Fixed.Contains(toolSwitch.Tool))
            throw new ArgumentException($"{toolSwitch.Tool} is never switched off.", nameof(toolSwitch));
        lock (_gate)
        {
            _store?.Save(toolSwitch);
            _set[(toolSwitch.Plugin, toolSwitch.Tool)] = toolSwitch;
        }
    }

    /// <summary>
    /// <paramref name="profile"/> as <paramref name="plugin"/>'s model is offered it: each of the agent's tools that is off
    /// leaves its tools and its skills' allowed tools, and every tool that is off, the harness's included, is denied over every
    /// pattern, which leaves a base tool out of the list (<see cref="BaseToolCatalog"/>).
    /// </summary>
    public PluginProfile Apply(string plugin, PluginProfile profile)
    {
        var off = new HashSet<string>(
            ReservedToolNames.All.Concat(profile.Tools.Select(t => t.Name)).Where(name => !IsOn(plugin, name)),
            StringComparer.Ordinal);
        if (off.Count == 0)
            return profile;

        return profile with
        {
            Tools = [.. profile.Tools.Where(t => !off.Contains(t.Name))],
            Skills =
            [
                .. profile.Skills.Select(s => s.AllowedTools is { } allowed && allowed.Any(off.Contains)
                    ? s with { AllowedTools = [.. allowed.Where(t => !off.Contains(t))] }
                    : s),
            ],
            Permissions =
            [
                .. profile.Permissions ?? [],
                .. off.Order(StringComparer.Ordinal).Select(tool => new PermissionRule { Permission = tool, Pattern = "*", Action = PermissionActions.Deny }),
            ],
        };
    }
}
