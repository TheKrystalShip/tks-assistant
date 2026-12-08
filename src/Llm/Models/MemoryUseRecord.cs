namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One saved entry a host put beside a turn's message for the model to answer from: its key, its one line as it stood, and
/// how it was found (<c>words</c>, <c>meaning</c> or <c>both</c>). Recorded with the turn, so a surface shows it after a reload.
/// <paramref name="Knowledge"/> marks a section of the agent's knowledge, which is no one person's; <paramref name="File"/> a
/// file of the agent's indexed mount, whose key is its whole path.
/// </summary>
public sealed record MemoryUseRecord(string Key, string Summary, string Match, bool Knowledge = false, bool File = false);
