namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A skill the harness loaded because a call needed it: its name, and its instructions as the model reads them after the
/// call's own result. They are read whole whatever the tool's result limit is, and leave the conversation whole or not at all.
/// </summary>
public sealed record LoadedSkill(string Name, string Text);
