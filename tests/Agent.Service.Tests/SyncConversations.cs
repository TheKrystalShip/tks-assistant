using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// The host's conversation store as its own consumer sees it, with the calls made synchronous. The
/// routes file everything under <see cref="AssistantConsumerOptions.Consumer"/>, so a test that looks
/// at what a route wrote, or seeds what a route will read, does so as that consumer.
/// </summary>
internal sealed class SyncConversations(IConversationStore store)
{
    private static readonly string Consumer = new AssistantConsumerOptions().Consumer;

    public IReadOnlyList<ConversationSummary> ListConversations(string scopeKey) =>
        store.ListConversationsAsync(Consumer, scopeKey).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationEntry> GetHistory(string conversationId) =>
        store.GetHistoryAsync(Consumer, conversationId).GetAwaiter().GetResult();

    public ConversationPreferences GetPreferences(string conversationId) =>
        store.GetPreferencesAsync(Consumer, conversationId).GetAwaiter().GetResult();

    public long AppendTurn(ConversationTurnRecord turn) =>
        store.AppendTurnAsync(Consumer, turn).GetAwaiter().GetResult();
}
