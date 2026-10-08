using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// In-memory <see cref="IConversationStore"/> test double: records the appended turns and checkpoints,
/// and mirrors the real store's model-context projection. <see cref="Messages"/> is that projection —
/// what the model replays for each turn after the latest checkpoint (prompt, tool calls, reply) — the
/// view the agent tests assert persistence against. Conversations are scoped by consumer, as the real
/// store scopes them; <see cref="Messages"/>, <see cref="Turns"/> and <see cref="Checkpoints"/> span all
/// of them, which is the same thing in a test that uses one.
/// </summary>
internal sealed class TestConversationStore : IConversationStore
{
    private readonly List<ConversationEntry> _entries = new();
    // Per-conversation entries, in append order, keyed by (consumer, conversation id).
    private readonly Dictionary<(string Consumer, string Id), List<ConversationEntry>> _byConversation = new();
    // Soft-deleted conversations (hidden from ListConversations). Latest-wins: appending content to a
    // conversation un-hides it (see Track), mirroring the real store's newest-entry rule.
    private readonly HashSet<(string Consumer, string Id)> _deleted = new();

    /// <summary>Every turn appended, in order.</summary>
    public List<ConversationTurnRecord> Turns { get; } = new();

    /// <summary>Every checkpoint summary appended, in order.</summary>
    public List<string> Checkpoints { get; } = new();

    public Task<IReadOnlyList<ConversationEntry>> GetHistoryAsync(
        string consumer, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationEntry>>(
            _byConversation.TryGetValue((consumer, conversationId), out var entries) ? entries.ToArray() : []);

    public Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string consumer, string scopeKey, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        // Mirror the real store: the scope key itself OR its ":"-children, most-recently-active first.
        var prefix = scopeKey + ":";
        IReadOnlyList<ConversationSummary> summaries = _byConversation
            .Where(kv => kv.Key.Consumer == consumer
                         && (kv.Key.Id == scopeKey || kv.Key.Id.StartsWith(prefix, StringComparison.Ordinal))
                         && (includeDeleted || !_deleted.Contains(kv.Key))
                         && kv.Value.Count > 0)
            .Select(kv => Summarize(kv.Key, kv.Value))
            .OrderByDescending(s => s.LastActivityAt)
            .ToList();
        return Task.FromResult(summaries);
    }

    public Task<IReadOnlyList<ConversationActor>> ListActorsAsync(
        string consumer, string surfacePrefix, CancellationToken cancellationToken = default)
    {
        // Mirror the real store: group by the id up to its SECOND ':' ({surface}:{user}), or the whole
        // id when it has no chat segment.
        var surface = surfacePrefix.TrimEnd(':');
        IReadOnlyList<ConversationActor> actors = _byConversation
            .Where(kv => kv.Key.Consumer == consumer
                         && (kv.Key.Id == surface || kv.Key.Id.StartsWith(surface + ":", StringComparison.Ordinal)))
            .GroupBy(kv =>
            {
                var rest = kv.Key.Id.Length > surface.Length ? kv.Key.Id[(surface.Length + 1)..] : string.Empty;
                var cut = rest.IndexOf(':');
                return cut < 0 ? rest : rest[..cut];
            })
            .Select(g => new ConversationActor
            {
                Surface = surface,
                UserId = g.Key,
                UserDisplay = g.SelectMany(kv => kv.Value)
                    .Where(e => e.Kind == ConversationEntryKind.Turn && e.Turn!.UserDisplay is not null)
                    .Select(e => e.Turn!.UserDisplay)
                    .LastOrDefault(),
                ConversationCount = g.Count(),
                DeletedCount = g.Count(kv => _deleted.Contains(kv.Key)),
                TurnCount = g.SelectMany(kv => kv.Value).Count(e => e.Kind == ConversationEntryKind.Turn),
                FirstActivityAt = g.Min(kv => kv.Value[0].CreatedAt),
                LastActivityAt = g.Max(kv => kv.Value[^1].CreatedAt),
            })
            .OrderByDescending(a => a.LastActivityAt)
            .ToList();
        return Task.FromResult(actors);
    }

    private ConversationSummary Summarize((string Consumer, string Id) key, List<ConversationEntry> entries)
    {
        var turns = entries.Where(e => e.Kind == ConversationEntryKind.Turn).ToList();
        return new ConversationSummary
        {
            ConversationId = key.Id,
            Title = ConversationTitle.For(turns.Count > 0 ? turns[0].Turn!.UserPrompt : null),
            CreatedAt = entries[0].CreatedAt,
            LastActivityAt = entries[^1].CreatedAt,
            TurnCount = turns.Count,
            UserDisplay = turns.LastOrDefault(t => t.Turn!.UserDisplay is not null)?.Turn!.UserDisplay,
            Deleted = _deleted.Contains(key),
            ErrorTurns = turns.Count(t => t.Turn!.Outcome == TurnOutcome.Error),
            CapHitTurns = turns.Count(t => t.Turn!.Outcome == TurnOutcome.CapHit),
            EmptyTurns = turns.Count(t => t.Turn!.Outcome == TurnOutcome.Empty),
        };
    }

    public Task<IReadOnlyList<LlmMessage>> GetModelContextAsync(
        string consumer, string conversationId, bool attributeSpeakers = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Project(
            _byConversation.TryGetValue((consumer, conversationId), out var entries) ? entries : [],
            attributeSpeakers));

    private static IReadOnlyList<LlmMessage> Project(IReadOnlyList<ConversationEntry> entries, bool attributeSpeakers)
    {
        var messages = new List<LlmMessage>();
        var lastCheckpoint = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Kind == ConversationEntryKind.Checkpoint)
            {
                lastCheckpoint = i;
                break;
            }
        }

        var start = 0;
        if (lastCheckpoint >= 0)
        {
            // A checkpoint carrying nothing is a reset — no recap message, so the replay is exactly the
            // turns after it. Mirrors the real store, which is what makes this double worth asserting on.
            var summary = entries[lastCheckpoint].CheckpointSummary;
            if (!string.IsNullOrWhiteSpace(summary))
                messages.Add(LlmMessage.Assistant(summary));

            start = lastCheckpoint + 1;
        }

        for (var i = start; i < entries.Count; i++)
        {
            if (entries[i].Kind != ConversationEntryKind.Turn)
                continue;
            // The same projection the real store uses, so a test observes what the model observes.
            ModelContextProjection.AppendTurn(messages, entries[i].Turn!, attributeSpeakers);
        }

        return messages;
    }

    public Task<long> AppendTurnAsync(
        string consumer, ConversationTurnRecord turn, CancellationToken cancellationToken = default)
    {
        Turns.Add(turn);
        // Ids ascend across the whole log, like the real store's rowid — enough for a caller to tell one
        // turn from another, which is all the agent tests observe.
        var entry = ConversationEntry.ForTurn(turn) with { Id = ++_nextId };
        _entries.Add(entry);
        Track((consumer, turn.ConversationId), entry);
        return Task.FromResult(entry.Id);
    }

    private long _nextId;

    /// <summary>The verdict standing on each rated turn, keyed by turn id (latest-wins, like the store).</summary>
    public Dictionary<long, TurnFeedback?> Feedback { get; } = new();

    public Task<bool> SetTurnFeedbackAsync(
        string consumer, string conversationId, long turnId, TurnFeedbackRating? rating, string? note,
        CancellationToken cancellationToken = default)
    {
        // Mirror the real store's ownership check: an id that is not a turn of THIS conversation of THIS
        // consumer is refused, so a test can assert the guard without reaching for SQLite.
        var owned = _byConversation.TryGetValue((consumer, conversationId), out var entries)
            && entries.Any(e => e.Kind == ConversationEntryKind.Turn && e.Id == turnId);
        if (!owned) return Task.FromResult(false);

        Feedback[turnId] = rating is null ? null : new TurnFeedback(rating.Value, note, DateTimeOffset.UtcNow);
        return Task.FromResult(true);
    }

    /// <summary>The switches standing on each conversation, keyed by id.</summary>
    public Dictionary<string, ConversationPreferences> Preferences { get; } = new(StringComparer.Ordinal);

    public Task<ConversationPreferences> GetPreferencesAsync(
        string consumer, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Preferences.TryGetValue(conversationId, out var p) ? p : ConversationPreferences.Unset);

    public async Task SetPreferencesAsync(
        string consumer, string conversationId, ConversationPreferences delta,
        CancellationToken cancellationToken = default)
    {
        // Mirror the real store: the write is a DELTA, so a null field leaves what stands rather than
        // clearing it — which is what lets the two switches be set independently.
        if (delta.Think is null && delta.Autorun is null)
            return;

        var standing = await GetPreferencesAsync(consumer, conversationId, cancellationToken);
        Preferences[conversationId] = new ConversationPreferences(
            delta.Think ?? standing.Think,
            delta.Autorun ?? standing.Autorun);
    }

    public Task<bool> CreateConversationAsync(
        string consumer, string conversationId, CancellationToken cancellationToken = default)
    {
        // Idempotent by existence, like the real store: a conversation that already holds entries is a
        // conversation, and re-creating it would claim a second beginning.
        if (_byConversation.ContainsKey((consumer, conversationId)))
            return Task.FromResult(false);
        _byConversation[(consumer, conversationId)] = new List<ConversationEntry>();
        return Task.FromResult(true);
    }

    public Task AddCheckpointAsync(
        string consumer, string conversationId, string summary, CancellationToken cancellationToken = default)
    {
        Checkpoints.Add(summary);
        var entry = ConversationEntry.ForCheckpoint(summary, DateTimeOffset.UtcNow) with { Id = ++_nextId };
        _entries.Add(entry);
        Track((consumer, conversationId), entry);
        return Task.CompletedTask;
    }

    /// <summary>A checkpoint carrying nothing, exactly as the real store records one.</summary>
    public Task ResetAsync(string consumer, string conversationId, CancellationToken cancellationToken = default) =>
        AddCheckpointAsync(consumer, conversationId, string.Empty, cancellationToken);

    public Task SoftDeleteAsync(string consumer, string conversationId, CancellationToken cancellationToken = default)
    {
        _deleted.Add((consumer, conversationId));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The roll-up is a SQL derivation over the real log; this double exists to observe what the agent
    /// loop writes, so re-deriving it here would test the double rather than the store. Callers that
    /// need real numbers use <c>SqliteConversationStore</c> against a temp file.
    /// </summary>
    public Task<ConversationStats> GetStatsAsync(
        string consumer, string surfacePrefix, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("TestConversationStore does not derive statistics; use SqliteConversationStore.");

    private void Track((string Consumer, string Id) key, ConversationEntry entry)
    {
        _deleted.Remove(key);   // new content supersedes a prior soft-delete (a resume)
        if (!_byConversation.TryGetValue(key, out var list))
            _byConversation[key] = list = new List<ConversationEntry>();
        list.Add(entry);
    }

    /// <summary>The model-replay projection across all stored turns — the view the agent persists into.</summary>
    public IReadOnlyList<LlmMessage> Messages => Project(_entries, attributeSpeakers: false);
}
