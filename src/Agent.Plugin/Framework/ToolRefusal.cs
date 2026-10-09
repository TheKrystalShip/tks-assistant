namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a domain throws for "you may not" or "it does not exist". The tool answers with
/// <see cref="Exception.Message"/> as an error result the model reads; nothing is logged, because a
/// refusal is a correct answer and not a fault.
/// </summary>
public sealed class ToolRefusal(string message) : Exception(message);
