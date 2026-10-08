using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// The host's conversation store as its own plugin sees it, with the calls made synchronous. The
/// routes file everything under <see cref="AssistantPluginOptions.Plugin"/>, so a test that looks
/// at what a route wrote, or seeds what a route will read, does so as that plugin.
/// </summary>
internal sealed class SyncConversations(IConversationStore store)
{
    private static readonly string Plugin = new AssistantPluginOptions().Plugin;

    public IReadOnlyList<ConversationSummary> ListConversations(string scopeKey) =>
        store.ListConversationsAsync(Plugin, scopeKey).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationEntry> GetHistory(string conversationId) =>
        store.GetHistoryAsync(Plugin, conversationId).GetAwaiter().GetResult();

    public ConversationPreferences GetPreferences(string conversationId) =>
        store.GetPreferencesAsync(Plugin, conversationId).GetAwaiter().GetResult();

    public long AppendTurn(ConversationTurnRecord turn) =>
        store.AppendTurnAsync(Plugin, turn).GetAwaiter().GetResult();
}
