namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A skill the harness loaded because a call needed it: its name, and its instructions as the model reads them after the
/// call's own result. They are read whole whatever the tool's result limit is, and never cleared from the conversation.
/// </summary>
public sealed record LoadedSkill(string Name, string Text);
