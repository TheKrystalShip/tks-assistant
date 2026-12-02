namespace TheKrystalShip.Llm.Models;

/// <summary>
/// Token accounting for a single model call, reported by the backend. <see cref="PromptTokens"/>
/// is the assembled prompt the model evaluated this turn (system prompt + windowed history + the
/// user message); <see cref="ResponseTokens"/> is what it generated. Their sum
/// (<see cref="UsedTokens"/>) is how much of the <see cref="ContextWindow"/> the turn occupied —
/// the figure surfaces verbatim so callers can show "used / available" in tokens, never a
/// percentage.
/// <para>
/// <see cref="CachedTokens"/> is how many of the <see cref="PromptTokens"/> the backend read from its
/// cache instead of evaluating; null when the backend does not say, which is not the same as none.
/// </para>
/// <para>
/// <see cref="Verbatim"/> is whether <see cref="PromptTokens"/> counts the request exactly as the harness sent it. A backend
/// that answers from a conversation it kept reads what that conversation holds, which is not always what the request
/// replays (the reminder a person's earlier message was sent with, for one), and then says it is not verbatim.
/// </para>
/// <para>
/// This is per-turn occupancy, not a cumulative session total: the conversation is a rolling
/// window with a fresh system prompt each turn, so usage is recomputed every turn — which is also
/// why a "/compact" visibly drops it.
/// </para>
/// </summary>
public sealed record LlmUsage(int PromptTokens, int ResponseTokens, int ContextWindow, int? CachedTokens = null, bool Verbatim = true)
{
    /// <summary>Tokens occupied by this turn = prompt + generated response.</summary>
    public int UsedTokens => PromptTokens + ResponseTokens;

    /// <summary>Tokens still free in the context window (never negative).</summary>
    public int RemainingTokens => Math.Max(0, ContextWindow - UsedTokens);
}
