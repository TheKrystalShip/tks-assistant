using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A <see cref="SqliteConversationStore"/> read as one plugin, with its calls made synchronous. The
/// store's work is synchronous underneath its async surface, so a test can state what it asserts without
/// an <c>await</c> on every line; the plugin is fixed per instance, so a test of scoping builds two over
/// one file.
/// </summary>
internal sealed class SyncConversationStore(IConversationStore store, string plugin)
{

    public IReadOnlyList<ConversationSummary> ListConversations(string scopeKey, bool includeDeleted = false) =>
        store.ListConversationsAsync(plugin, scopeKey, includeDeleted).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationSummary> ListAll(bool includeDeleted = true) =>
        store.ListAllConversationsAsync(plugin, includeDeleted).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationEntry> ListTurns(DateTimeOffset? from = null, DateTimeOffset? until = null) =>
        store.ListTurnsAsync(plugin, from, until).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationActor> ListActors(string surfacePrefix) =>
        store.ListActorsAsync(plugin, surfacePrefix).GetAwaiter().GetResult();

    public ConversationStats GetStats(string surfacePrefix) =>
        store.GetStatsAsync(plugin, surfacePrefix).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationEntry> GetHistory(string conversationId) =>
        store.GetHistoryAsync(plugin, conversationId).GetAwaiter().GetResult();

    public IReadOnlyList<LlmMessage> GetModelContext(string conversationId, bool attributeSpeakers = false) =>
        store.GetModelContextAsync(plugin, conversationId, attributeSpeakers).GetAwaiter().GetResult();

    public long AppendTurn(ConversationTurnRecord turn) =>
        store.AppendTurnAsync(plugin, turn).GetAwaiter().GetResult();

    public void AddCheckpoint(string conversationId, string summary) =>
        store.AddCheckpointAsync(plugin, conversationId, summary).GetAwaiter().GetResult();

    public void Reset(string conversationId) =>
        store.ResetAsync(plugin, conversationId).GetAwaiter().GetResult();

    public BranchOutcome CreateBranch(string parentId, string branchId, long? throughRecordId) =>
        store.CreateBranchAsync(plugin, parentId, branchId, throughRecordId).GetAwaiter().GetResult();

    public BranchSource? GetBranchSource(string conversationId) =>
        store.GetBranchSourceAsync(plugin, conversationId).GetAwaiter().GetResult();

    public IReadOnlyList<string> ListAncestors(string conversationId) =>
        store.ListAncestorsAsync(plugin, conversationId).GetAwaiter().GetResult();

    public IReadOnlyList<BranchListing> ListBranches(string conversationId) =>
        store.ListBranchesAsync(plugin, conversationId).GetAwaiter().GetResult();

    public void SoftDelete(string conversationId) =>
        store.SoftDeleteAsync(plugin, conversationId).GetAwaiter().GetResult();

    public bool SetTurnFeedback(string conversationId, long turnId, TurnFeedbackRating? rating, string? note) =>
        store.SetTurnFeedbackAsync(plugin, conversationId, turnId, rating, note).GetAwaiter().GetResult();

    public void RecordConfirmation(string conversationId, string handle, string status, string? result) =>
        store.RecordConfirmationAsync(plugin, conversationId, handle, status, result).GetAwaiter().GetResult();

    public ConversationPreferences GetPreferences(string conversationId) =>
        store.GetPreferencesAsync(plugin, conversationId).GetAwaiter().GetResult();

    public void SetPreferences(string conversationId, ConversationPreferences delta) =>
        store.SetPreferencesAsync(plugin, conversationId, delta).GetAwaiter().GetResult();

    public IReadOnlyList<ConversationRuleState> GetRules(string conversationId) =>
        store.GetRulesAsync(plugin, conversationId).GetAwaiter().GetResult();

    public void SetRule(string conversationId, string permission, bool allowed, DateTimeOffset at) =>
        store.SetRuleAsync(plugin, conversationId, permission, permission + " title", allowed, at).GetAwaiter().GetResult();

    public bool CreateConversation(string conversationId) =>
        store.CreateConversationAsync(plugin, conversationId).GetAwaiter().GetResult();
}

/// <summary>An <see cref="IMemoryStore"/> with its calls made synchronous, for the same reason.</summary>
internal sealed class SyncMemoryStore(IMemoryStore store)
{
    public IReadOnlyList<MemoryRecord> List(string person, string agent) =>
        store.ListAsync(person, agent).GetAwaiter().GetResult();

    public MemoryRecord? Get(string person, string agent, string key) =>
        store.GetAsync(person, agent, key).GetAwaiter().GetResult();

    public bool Write(string person, MemoryRecord memory) =>
        store.WriteAsync(person, memory).GetAwaiter().GetResult();

    public bool Forget(string person, string agent, string key) =>
        store.ForgetAsync(person, agent, key).GetAwaiter().GetResult();

    public int Count(string person, string agent) =>
        store.CountAsync(person, agent).GetAwaiter().GetResult();

    public IReadOnlyList<(string Person, string Agent)> Owners() =>
        store.OwnersAsync().GetAwaiter().GetResult();

    public IReadOnlyList<MemoryMatch> Search(string person, string agent, string query, int limit = 8) =>
        store.SearchAsync(person, agent, query, limit).GetAwaiter().GetResult();
}
