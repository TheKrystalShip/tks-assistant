using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Conversation;

/// <summary>
/// Folds a conversation into a checkpoint when the turn that just ran left its context window close to
/// full.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nobody is going to ask for this.</b> A conversation that is never compacted grows until the
/// backend drops the front of it, and the first anybody knows is the assistant having forgotten
/// something they never told it to forget. A room shared by a channel makes that certain: it is one
/// conversation for the life of the place, and the people talking into it have no reason to know a
/// context window exists.
/// </para>
/// <para>
/// <b>Measured, never estimated.</b> The trigger is the occupancy the backend reported for the turn
/// that just ran. A turn that reported none is left alone rather than compacted on a guess.
/// </para>
/// <para>
/// <b>Failure is logged and swallowed.</b> Compaction is a model call, and one that fails costs a larger
/// context next turn — not an answer. Raising it would report a fault against a turn that has already
/// succeeded and whose reply is in front of the person.
/// </para>
/// </remarks>
public static class ContextCompaction
{
    /// <param name="compactor">What folds the conversation.</param>
    /// <param name="plugin">The plugin the conversation belongs to.</param>
    /// <param name="conversationId">The conversation the turn ran in.</param>
    /// <param name="family">The prompt family the turn ran under; the compaction runs on its slot.</param>
    /// <param name="usage">What the backend reported the turn occupied, or null when it reported nothing.</param>
    /// <param name="atPercent">How full the window has to be, in percent. Zero or less never compacts.</param>
    /// <param name="logger">Where a compaction, or a failed one, is reported.</param>
    /// <param name="cancellationToken">Cancels the compaction.</param>
    /// <returns>Whether the conversation was compacted.</returns>
    public static async Task<bool> CompactIfFullAsync(
        IConversationCompactor compactor,
        string plugin,
        string conversationId,
        string family,
        LlmUsage? usage,
        int atPercent,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (atPercent <= 0 || usage is null || usage.ContextWindow <= 0)
            return false;

        if (usage.UsedTokens * 100L < usage.ContextWindow * (long)atPercent)
            return false;

        try
        {
            var result = await compactor.CompactAsync(plugin, conversationId, family, cancellationToken);
            if (result.IsFailure)
            {
                logger.LogWarning(
                    "Could not compact {Conversation} at {Used}/{Window} tokens: {Reason}",
                    conversationId, usage.UsedTokens, usage.ContextWindow, result.Error);
                return false;
            }

            if (!result.Value!.Compacted)
                return false;

            logger.LogInformation(
                "Compacted {Conversation}, which was using {Used} of {Window} tokens",
                conversationId, usage.UsedTokens, usage.ContextWindow);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not compact {Conversation}", conversationId);
            return false;
        }
    }
}
