using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Folds a conversation's replayed history into a checkpoint summary — preserving
/// continuity while freeing context. The programmatic analogue of a "/compact" command, and
/// surface-agnostic: any host (CLI REPL, Discord bot, web session) can offer it over the same
/// <see cref="IConversationStore"/>.
/// </summary>
public interface IConversationCompactor
{
    /// <summary>
    /// Summarizes the conversation identified by <paramref name="plugin"/> and
    /// <paramref name="conversationId"/> and replays that summary in place of its history. A no-op
    /// (returning <see cref="CompactionOutcome.Nothing"/>) when there is too little history to be
    /// worth a model round-trip. Returns a failure if the model call fails; the stored history is
    /// left untouched on failure or cancellation.
    /// </summary>
    /// <param name="plugin">The plugin the conversation belongs to.</param>
    /// <param name="conversationId">The conversation to summarize.</param>
    /// <param name="cancellationToken">Cancels the compaction.</param>
    /// <param name="family">
    /// The prompt family the conversation's turns run under. The summary request runs on that family's
    /// slot, so the only cached prefix it can disturb is the conversation's own.
    /// </param>
    Task<Result<CompactionOutcome>> CompactAsync(
        string plugin,
        string conversationId,
        string family,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Folds the front of the conversation into a checkpoint and keeps its newest turns verbatim behind
    /// it, as many whole turns as fit in <paramref name="keepTailTokens"/>. Zero keeps none, which is
    /// what <see cref="CompactAsync(string, string, string, CancellationToken)"/> does. The checkpoint
    /// merges into the previous one when there is one.
    /// </summary>
    Task<Result<CompactionOutcome>> CompactAsync(
        string plugin,
        string conversationId,
        string family,
        int keepTailTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the summary <see cref="CompactAsync(string, string, string, int, CancellationToken)"/> would write
    /// now and holds it, writing no checkpoint. A later compaction of the conversation, from the same checkpoint,
    /// swaps the held summary in with the turns after it kept verbatim instead of writing one, when that tail fits.
    /// OpenCode's background summary. True when a summary is held.
    /// </summary>
    /// <remarks>
    /// With <paramref name="held"/>, the conversation as the model server holds it with its last reply, the summary is asked for
    /// as its next message, so the server reads only that. The turns to fold are named by how the first kept message begins;
    /// where another message begins alike, or what comes back is no summary, it is written by a request of its own, as without it.
    /// </remarks>
    Task<Result<bool>> PrepareAsync(
        string plugin,
        string conversationId,
        string family,
        int keepTailTokens,
        AgentRequestView? held = null,
        CancellationToken cancellationToken = default);
}
