namespace TheKrystalShip.Llm.Models;

/// <summary>An operator's switch of one tool of one agent: whether it is offered, and who set it when.</summary>
/// <param name="Plugin">The agent the switch is for.</param>
/// <param name="Tool">The tool's name, as the model calls it.</param>
/// <param name="On">Whether the tool is offered.</param>
/// <param name="By">The subject of the operator who set it.</param>
/// <param name="At">When it was set.</param>
public sealed record ToolSwitchRecord(string Plugin, string Tool, bool On, string By, DateTimeOffset At);
