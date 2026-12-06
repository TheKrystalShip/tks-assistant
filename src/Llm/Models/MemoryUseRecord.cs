namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One saved entry a host put beside a turn's message for the model to answer from: its key, its one line as it stood, and
/// how it was found (<c>words</c>, <c>meaning</c> or <c>both</c>). Recorded with the turn, so a surface shows it after a reload.
/// </summary>
public sealed record MemoryUseRecord(string Key, string Summary, string Match);
