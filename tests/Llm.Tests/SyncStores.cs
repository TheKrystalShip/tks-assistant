using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A <see cref="SqliteConversationStore"/> read as one consumer, with its calls made synchronous. The
/// store's work is synchronous underneath its async surface, so a test can state what it asserts without
/// an <c>await</c> on every line; the consumer is fixed per instance, so a test of scoping builds two over
/// one file.
/// </summary>
internal sealed class SyncConversationStore(IConversationStore store, string consumer)
{

    public IReadOnlyList<ConversationSummary> ListConversations(string scopeKey, bool includeDeleted = false) =>
        store.ListConversationsAsync(consumer, scopeKey, includeDeleted).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationActor> ListActors(string surfacePrefix) =>
        store.ListActorsAsync(consumer, surfacePrefix).GetAwaiter().GetResult();

    public ConversationStats GetStats(string surfacePrefix) =>
        store.GetStatsAsync(consumer, surfacePrefix).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationEntry> GetHistory(string conversationId) =>
        store.GetHistoryAsync(consumer, conversationId).GetAwaiter().GetResult();

    public IReadOnlyList<LlmMessage> GetModelContext(string conversationId, bool attributeSpeakers = false) =>
        store.GetModelContextAsync(consumer, conversationId, attributeSpeakers).GetAwaiter().GetResult();

    public long AppendTurn(ConversationTurnRecord turn) =>
        store.AppendTurnAsync(consumer, turn).GetAwaiter().GetResult();

    public void AddCheckpoint(string conversationId, string summary) =>
        store.AddCheckpointAsync(consumer, conversationId, summary).GetAwaiter().GetResult();

    public void Reset(string conversationId) =>
        store.ResetAsync(consumer, conversationId).GetAwaiter().GetResult();

    public void SoftDelete(string conversationId) =>
        store.SoftDeleteAsync(consumer, conversationId).GetAwaiter().GetResult();

    public bool SetTurnFeedback(string conversationId, long turnId, TurnFeedbackRating? rating, string? note) =>
        store.SetTurnFeedbackAsync(consumer, conversationId, turnId, rating, note).GetAwaiter().GetResult();

    public ConversationPreferences GetPreferences(string conversationId) =>
        store.GetPreferencesAsync(consumer, conversationId).GetAwaiter().GetResult();

    public void SetPreferences(string conversationId, ConversationPreferences delta) =>
        store.SetPreferencesAsync(consumer, conversationId, delta).GetAwaiter().GetResult();

    public bool CreateConversation(string conversationId) =>
        store.CreateConversationAsync(consumer, conversationId).GetAwaiter().GetResult();
}

/// <summary>An <see cref="IMemoryStore"/> with its calls made synchronous, for the same reason.</summary>
internal sealed class SyncMemoryStore(IMemoryStore store)
{
    public IReadOnlyList<MemoryRecord> List(string person) =>
        store.ListAsync(person).GetAwaiter().GetResult();

    public MemoryRecord? Get(string person, string key) =>
        store.GetAsync(person, key).GetAwaiter().GetResult();

    public bool Write(string person, MemoryRecord memory) =>
        store.WriteAsync(person, memory).GetAwaiter().GetResult();

    public bool Forget(string person, string key) =>
        store.ForgetAsync(person, key).GetAwaiter().GetResult();

    public int Count(string person) =>
        store.CountAsync(person).GetAwaiter().GetResult();
}
