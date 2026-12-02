namespace TheKrystalShip.Llm.Models;

/// <summary>A request as the model reads it: what is in the context window.</summary>
/// <param name="Messages">The system prompt, the preamble, the replayed history, then the turn's own messages.</param>
/// <param name="Tools">The tools on offer, which count against the window.</param>
/// <param name="TurnStart">The index in <paramref name="Messages"/> of the first message of the turn, or the count when there is none.</param>
/// <param name="Usage">The backend's latest count of a request of the turn; null when it has made none.</param>
/// <param name="Think">Whether the turn runs with reasoning on, which the chat template renders into the prompt.</param>
public sealed record AgentRequestView(
    IReadOnlyList<LlmMessage> Messages, IReadOnlyList<LlmToolDefinition> Tools, int TurnStart, LlmUsage? Usage, bool Think = false);
