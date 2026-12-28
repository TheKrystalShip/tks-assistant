using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The <see cref="ITurnRunner"/> of a model the library asks itself: prepends the host-built system prompt, drives the
/// model↔tool loop, persists the conversation, and
/// returns the final reply text plus the producing call's token usage. It can also be asked beside a conversation, and
/// says what a request holds. Stateful only through the conversation store; safe to share as a singleton.
/// </summary>
public interface ILlmAgent : ITurnRunner
{
    /// <summary>
    /// Runs the turn and answers with its reply: the final <see cref="AgentEvent"/> of
    /// <see cref="ITurnRunner.RunStreamAsync"/>, read off the same stream, so a buffered caller and a streaming one
    /// get the same turn. A failure in the backend is a failed result; a cancellation through
    /// <paramref name="cancellationToken"/> is recorded as a cancelled turn and rethrown.
    /// </summary>
    Task<Result<AgentRunResult>> RunAsync(AgentTurn turn, CancellationToken cancellationToken = default);

    /// <summary>
    /// The request <paramref name="turn"/> would open with, minus a prompt of its own: the system prompt, the
    /// preamble and the replayed history as the conversation stands, with the tools on offer. Nothing is
    /// sent and nothing is fitted.
    /// </summary>
    Task<AgentRequestView> PreviewAsync(AgentTurn turn, CancellationToken cancellationToken = default);

    /// <summary>
    /// The request a running turn of the conversation is working on: its messages as they stood at the turn's
    /// latest model call and the tool results gathered since. Null when no turn of the conversation runs.
    /// </summary>
    AgentRequestView? Working(string plugin, string conversationId);
}
