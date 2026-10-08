using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Runs a full agent turn: prepends the host-built system prompt, drives the
/// model↔tool loop (honoring the per-call gate), persists the conversation, and
/// returns the final reply text plus the producing call's token usage. Stateful
/// only through the conversation store; safe to share as a singleton.
/// </summary>
public interface ILlmAgent
{
    /// <summary>
    /// Runs the turn and answers with its reply: the final <see cref="AgentEvent"/> of
    /// <see cref="RunStreamAsync"/>, read off the same stream, so a buffered caller and a streaming one
    /// get the same turn. A failure in the backend is a failed result; a cancellation through
    /// <paramref name="cancellationToken"/> is recorded as a cancelled turn and rethrown.
    /// </summary>
    Task<Result<AgentRunResult>> RunAsync(AgentTurn turn, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drives the model↔tool loop and yields <see cref="AgentEvent"/>s as they happen — content
    /// <c>Token</c>s for the reply, <c>ToolStart</c>/<c>ToolResult</c> around tool rounds — ending with
    /// exactly one terminal <c>Final</c> (the full reply text) or <c>Error</c>. The whole turn is
    /// recorded once, at its end: the prompt, the tool trajectory and the final reply.
    /// </summary>
    IAsyncEnumerable<AgentEvent> RunStreamAsync(AgentTurn turn, CancellationToken cancellationToken = default);
}
