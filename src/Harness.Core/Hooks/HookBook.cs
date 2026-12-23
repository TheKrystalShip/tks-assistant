using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Hooks;

/// <summary>What changing an agent's hooks came to: null when it was done.</summary>
/// <param name="Refusal">Why it was not.</param>
/// <param name="Unknown">Whether the agent has no such hook, rather than the change being wrong.</param>
public sealed record HookRefusal(string Refusal, bool Unknown = false);

/// <summary>
/// Every hook of every agent: the harness's own, each with its switch, and those the host's operators wrote. A surface lists
/// and changes them here (an operators' page, an app's settings), and each turn takes the ones that are on as it starts.
/// The model is never told of a hook, so a change registers no profile and costs no prefix.
/// </summary>
public sealed class HookBook
{
    /// <summary>The most hooks the operators write for one agent.</summary>
    public const int MaxWritten = 50;

    // The harness's hooks as a person reads them, in the order they run.
    private static readonly (string Name, string Title, string Description)[] Own =
    [
        (TurnGates.Todo, "Unfinished to-do list", "Sends the assistant on when it stops with items of its list still open."),
        (ReplyChecks.UnmadeChangeName, "A change that wasn't made", "Catches an answer that says something was changed when nothing was."),
        (ReplyChecks.UnreadResultsName, "Results left unread", "Catches \"I couldn't find it\" when a page it was pointed at was never read."),
        (ReplyChecks.UnbackedFollowUpName, "A promise to come back", "Catches a promise to report later when nothing is set up to do it."),
        (ReplyChecks.DeferredLookName, "Offering instead of doing", "Catches an answer that promises to look something up and stops there."),
        (ReplyChecks.FabricatedFigureName, "A number from nowhere", "Catches a number of four digits or more that nothing it read contains."),
    ];

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Hook), HookSwitchRecord> _switches = [];
    private readonly Dictionary<(string Plugin, string Name), WrittenHook> _written = [];
    private readonly Dictionary<(string Plugin, string Hook), HookBreak> _broken = [];
    private readonly ProfileRegistry _registry;
    private readonly BaseToolCatalog _baseTools;
    private readonly HarnessOptions _options;
    private readonly IHookStore? _store;
    private readonly TimeProvider _clock;

    public HookBook(
        ProfileRegistry registry, BaseToolCatalog baseTools, IOptions<HarnessOptions> options, TimeProvider clock, IHookStore? store = null)
    {
        _registry = registry;
        _baseTools = baseTools;
        _options = options.Value;
        _clock = clock;
        _store = store;
        foreach (var kept in store?.Switches() ?? [])
            _switches[(kept.Plugin, kept.Hook)] = kept;
        foreach (var kept in store?.Written() ?? [])
            _written[(kept.Plugin, kept.Name)] = kept;
    }

    /// <summary>What a person calls the hook <paramref name="name"/> of <paramref name="plugin"/>.</summary>
    public string TitleOf(string plugin, string name)
    {
        if (Own.FirstOrDefault(o => o.Name == name) is { Title: { } title })
            return title;
        lock (_gate)
            return _written.TryGetValue((plugin, name), out var written) ? written.Title : name;
    }

    /// <summary>Whether <paramref name="hook"/>, one of the harness's own, runs in <paramref name="plugin"/>'s turns.</summary>
    public bool IsOn(string plugin, string hook)
    {
        lock (_gate)
            return _switches.TryGetValue((plugin, hook), out var set) ? set.On : hook != ReplyChecks.DeferredLookName || _options.DeferredLookCheck;
    }

    /// <summary>The hooks the operators wrote for <paramref name="plugin"/> that are on, ready for a turn.</summary>
    internal IReadOnlyList<ITurnHook> WrittenFor(string plugin)
    {
        lock (_gate)
            return [.. Mine(plugin).Where(w => w.On).Select(w => new OperatorHook(w))];
    }

    /// <summary>Every hook of <paramref name="plugin"/> that applies to it; null when it has registered no profile.</summary>
    public HookList? List(string plugin)
    {
        if (_registry.Given(plugin) is not { } given)
            return null;

        // The checks that apply are the ones the turns of this definition would ask, whatever is switched.
        var offered = _baseTools.For(given).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var applies = ProfileReplyReview.Checks(given, watching: offered.Contains(MonitorTool.Name) ? () => false : null)
            .Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (offered.Contains(TodoWriteTool.Name))
            applies.Add(TurnGates.Todo);

        lock (_gate)
        {
            var hooks = new List<HookInfo>();
            foreach (var (name, title, description) in Own.Where(o => applies.Contains(o.Name)))
            {
                var set = _switches.GetValueOrDefault((plugin, name));
                hooks.Add(new HookInfo
                {
                    Name = name, Title = title, Description = description, Source = HookSources.Assistant, Point = HookPoints.BeforeEnd,
                    On = IsOn(plugin, name), By = set?.By, At = set?.At, Broken = _broken.GetValueOrDefault((plugin, name)),
                });
            }

            hooks.AddRange(Mine(plugin).Select(w => new HookInfo
            {
                Name = w.Name, Title = w.Title, Source = HookSources.Operator, Point = PointOf(w.Does), On = w.On, By = w.By, At = w.At,
                Does = w.Does, Tools = w.Tools, Text = w.Text, Broken = _broken.GetValueOrDefault((plugin, w.Name)),
            }));
            return new HookList { Hooks = hooks };
        }
    }

    /// <summary>Switches <paramref name="name"/> on or off, from each conversation's next turn, as the operator <paramref name="by"/>.</summary>
    public HookRefusal? Set(string plugin, string name, bool on, string by)
    {
        if (List(plugin)?.Hooks.Any(h => h.Name == name) != true)
            return NoHook(name);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_written.TryGetValue((plugin, name), out var written))
                Keep(written with { On = on, By = by, At = now });
            else
            {
                var set = new HookSwitchRecord(plugin, name, on, by, now);
                _store?.Save(set);
                _switches[(plugin, name)] = set;
            }

            // Switched by hand, what broke is dealt with; should it break again, the next turn says so.
            _broken.Remove((plugin, name));
            return null;
        }
    }

    /// <summary>
    /// Keeps the hook <paramref name="by"/> wrote: a new one when <paramref name="name"/> is null, on from the start, and otherwise
    /// the one of that name, which stays on or off as it was.
    /// </summary>
    public HookRefusal? Write(string plugin, string? name, HookWrite hook, string by)
    {
        if (_registry.Given(plugin) is not { } given)
            return new HookRefusal("The agent's definition has not been read.", Unknown: true);
        if (Wrong(given, hook) is { } wrong)
            return new HookRefusal(wrong);

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            WrittenHook? standing = null;
            if (name is not null && !_written.TryGetValue((plugin, name), out standing))
                return NoHook(name);
            if (standing is null && Mine(plugin).Count >= MaxWritten)
                return new HookRefusal($"The assistant has {MaxWritten} written hooks already; remove one first.");

            Keep(new WrittenHook(
                plugin, standing?.Name ?? "own-" + Guid.NewGuid().ToString("N")[..12], hook.Title.Trim(), hook.Does,
                [.. hook.Tools.Distinct(StringComparer.Ordinal)], hook.Text.Trim(), standing?.On ?? true, by, now, standing?.CreatedAt ?? now));
            return null;
        }
    }

    /// <summary>Removes a hook an operator wrote. The harness's own are switched off instead.</summary>
    public HookRefusal? Remove(string plugin, string name)
    {
        lock (_gate)
        {
            if (!_written.Remove((plugin, name)))
                return Own.Any(o => o.Name == name) ? new HookRefusal("The assistant's own hooks are switched off, not removed.") : NoHook(name);
            _store?.Remove(plugin, name);
            _broken.Remove((plugin, name));
            return null;
        }
    }

    /// <summary>Notes the hook that broke and stopped a turn of <paramref name="plugin"/>, and answers how it is told.</summary>
    internal HookBreak Broke(string plugin, HookFault fault)
    {
        var broken = new HookBreak
        {
            Hook = fault.Hook, Title = TitleOf(plugin, fault.Hook), Point = HookPoints.NameOf(fault.Point), Tool = fault.Tool,
            Reason = fault.Reason, At = _clock.GetUtcNow(),
        };
        lock (_gate)
            _broken[(plugin, fault.Hook)] = broken;
        return broken;
    }

    /// <summary>Notes a turn that ended with none broken: the hooks every turn's end runs work again.</summary>
    internal void Worked(string plugin)
    {
        lock (_gate)
            foreach (var key in _broken.Where(b => b.Key.Plugin == plugin && b.Value.Point == HookPoints.BeforeEnd).Select(b => b.Key).ToList())
                _broken.Remove(key);
    }

    // The tools a hook is for are ones the agent's model may be offered, apart from those the loop itself stands on.
    private string? Wrong(PluginProfile given, HookWrite hook)
    {
        if (hook.Title.Trim().Length is 0 or > HookWrite.MaxTitle)
            return $"The hook needs a title of at most {HookWrite.MaxTitle} characters.";
        if (!HookActions.All.Contains(hook.Does))
            return "The hook needs what it does: hold, refuse or note.";
        if (hook.Text.Trim().Length is 0 or > HookWrite.MaxText)
            return $"The hook needs what the assistant is told, at most {HookWrite.MaxText} characters.";
        if (hook.Tools.Count is 0 or > HookWrite.MaxTools)
            return $"The hook needs the tools it is for, at most {HookWrite.MaxTools}.";
        var known = _baseTools.For(given).Select(t => t.Name).Concat(given.Tools.Select(t => t.Name)).ToHashSet(StringComparer.Ordinal);
        return hook.Tools.FirstOrDefault(t => !known.Contains(t) || ToolSwitches.Fixed.Contains(t)) is { } odd
            ? $"A hook cannot be for the tool {odd}."
            : null;
    }

    private static HookRefusal NoHook(string name) => new($"The assistant has no hook {name}.", Unknown: true);

    private static string PointOf(string does) => does == HookActions.Note ? HookPoints.AfterCall : HookPoints.BeforeCall;

    private List<WrittenHook> Mine(string plugin) =>
        [.. _written.Values.Where(w => w.Plugin == plugin).OrderBy(w => w.CreatedAt).ThenBy(w => w.Name, StringComparer.Ordinal)];

    private void Keep(WrittenHook hook)
    {
        _store?.Save(hook);
        _written[(hook.Plugin, hook.Name)] = hook;
    }
}

/// <summary>A hook an operator wrote, as it runs: its words, for the tools it is for.</summary>
internal sealed class OperatorHook(WrittenHook written) : ITurnHook
{
    public string Name => written.Name;

    public string Title => written.Title;

    public bool Sees(HookPoint point, string? tool) =>
        point == (written.Does == HookActions.Note ? HookPoint.AfterCall : HookPoint.BeforeCall)
        && tool is not null && written.Tools.Contains(tool, StringComparer.Ordinal);

    public ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken) =>
        new(written.Does == HookActions.Refuse ? CallVerdict.Refuse(written.Text) : CallVerdict.Hold(written.Text));

    // A call that failed has its own words to be read; the note is about what the tool did.
    public ValueTask<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken) =>
        new(result.IsError ? null : written.Text);
}
