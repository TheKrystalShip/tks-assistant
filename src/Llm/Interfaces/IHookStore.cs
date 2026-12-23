using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// What a host's operators set of the agents' hooks: which are switched, and the hooks they wrote. Read whole and kept, as a
/// turn asks for its hooks without waiting.
/// </summary>
public interface IHookStore
{
    /// <summary>Every switch, of every agent.</summary>
    IReadOnlyList<HookSwitchRecord> Switches();

    /// <summary>Every hook an operator wrote, of every agent, oldest first.</summary>
    IReadOnlyList<WrittenHook> Written();

    /// <summary>Keeps the switch, replacing the one that stood for its agent and hook.</summary>
    void Save(HookSwitchRecord hookSwitch);

    /// <summary>Keeps the hook, replacing the one of its agent and name.</summary>
    void Save(WrittenHook hook);

    /// <summary>Removes a hook an operator wrote.</summary>
    void Remove(string plugin, string name);
}
