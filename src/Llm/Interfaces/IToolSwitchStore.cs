using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The operators' switches of the agents' tools, one for each agent and tool that was ever switched. Read whole and kept,
/// as a profile is registered from them without waiting.
/// </summary>
public interface IToolSwitchStore
{
    /// <summary>Every switch, of every agent.</summary>
    IReadOnlyList<ToolSwitchRecord> All();

    /// <summary>Keeps the switch, replacing the one that stood for its agent and tool.</summary>
    void Save(ToolSwitchRecord toolSwitch);
}
