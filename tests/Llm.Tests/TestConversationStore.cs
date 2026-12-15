using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// In-memory <see cref="IConversationStore"/> test double: records the appended turns and checkpoints,
/// and mirrors the real store's model-context projection. <see cref="Messages"/> is that projection —
/// what the model replays for each turn after the latest checkpoint (prompt, tool calls, reply) — the
/// view the agent tests assert persistence against. Conversations are scoped by plugin, as the real
/// store scopes them; <see cref="Messages"/>, <see cref="Turns"/> and <see cref="Checkpoints"/> span all
/// of them, which is the same thing in a test that uses one.
/// </summary>
internal sealed class TestConversationStore : IConversationStore
{
    private readonly List<ConversationEntry> _entries = new();
    // Per-conversation entries, in append order, keyed by (plugin, conversation id).
    private readonly Dictionary<(string Plugin, string Id), List<ConversationEntry>> _byConversation = new();
    // Soft-deleted conversations (hidden from ListConversations). Latest-wins: appending content to a
    // conversation un-hides it (see Track), mirroring the real store's newest-entry rule.
    private readonly HashSet<(string Plugin, string Id)> _deleted = new();

    /// <summary>Every turn appended, in order.</summary>
    public List<ConversationTurnRecord> Turns { get; } = new();

    /// <summary>Every checkpoint summary appended, in order.</summary>
    public List<string> Checkpoints { get; } = new();

    public Task<IReadOnlyList<ConversationEntry>> GetHistoryAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationEntry>>(
            _byConversation.TryGetValue((plugin, conversationId), out var entries) ? entries.ToArray() : []);

    public Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string plugin, string scopeKey, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        // Mirror the real store: the scope key itself OR its ":"-children, most-recently-active first.
        var prefix = scopeKey + ":";
        IReadOnlyList<ConversationSummary> summaries = _byConversation
            .Where(kv => kv.Key.Plugin == plugin
                         && (kv.Key.Id == scopeKey || kv.Key.Id.StartsWith(prefix, StringComparison.Ordinal))
                         && (includeDeleted || !_deleted.Contains(kv.Key))
                         && kv.Value.Count > 0)
            .Select(kv => Summarize(kv.Key, kv.Value))
            .OrderByDescending(s => s.LastActivityAt)
            .ToList();
        return Task.FromResult(summaries);
    }

    public Task<IReadOnlyList<ConversationSummary>> ListAllConversationsAsync(
        string plugin, bool includeDeleted = true, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationSummary>>(_byConversation
            .Where(kv => kv.Key.Plugin == plugin && (includeDeleted || !_deleted.Contains(kv.Key)) && kv.Value.Count > 0)
            .Select(kv => Summarize(kv.Key, kv.Value))
            .OrderByDescending(s => s.LastActivityAt)
            .ToList());

    public Task<IReadOnlyList<ConversationEntry>> ListTurnsAsync(
        string plugin, DateTimeOffset? from = null, DateTimeOffset? until = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationEntry>>(_byConversation
            .Where(kv => kv.Key.Plugin == plugin)
            .SelectMany(kv => kv.Value)
            .Where(e => e.Kind == ConversationEntryKind.Turn
                        && (from is null || e.CreatedAt >= from) && (until is null || e.CreatedAt < until))
            .OrderBy(e => e.CreatedAt)
            .ToList());

    public Task<IReadOnlyList<ConversationActor>> ListActorsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default)
    {
        // Mirror the real store: group by the id up to its SECOND ':' ({surface}:{user}), or the whole
        // id when it has no chat segment.
        var surface = surfacePrefix.TrimEnd(':');
        IReadOnlyList<ConversationActor> actors = _byConversation
            .Where(kv => kv.Key.Plugin == plugin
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

    private ConversationSummary Summarize((string Plugin, string Id) key, List<ConversationEntry> entries)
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
        string plugin, string conversationId, bool attributeSpeakers = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LlmMessage>>(Project(
            _byConversation.TryGetValue((plugin, conversationId), out var entries) ? entries : [],
            attributeSpeakers));

    public Task<ConversationReplay> GetReplayAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Replay(_byConversation.TryGetValue((plugin, conversationId), out var entries) ? entries : []));

    private static List<LlmMessage> Project(IReadOnlyList<ConversationEntry> entries, bool attributeSpeakers) =>
        // The same projection the real store uses, so a test observes what the model observes.
        ModelContextProjection.Replay(Replay(entries), attributeSpeakers);

    // Mirrors the real store: the latest checkpoint's summary, the turns it keeps behind it, and every
    // turn after it. A checkpoint carrying nothing is a reset and replays no summary.
    private static ConversationReplay Replay(IReadOnlyList<ConversationEntry> entries)
    {
        var lastCheckpoint = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Kind == ConversationEntryKind.Checkpoint)
            {
                lastCheckpoint = i;
                break;
            }
        }

        var summary = lastCheckpoint >= 0 ? entries[lastCheckpoint].CheckpointSummary : null;
        var replayFrom = lastCheckpoint >= 0 ? entries[lastCheckpoint].ReplayFromId : null;
        var turns = entries
            .Select((entry, index) => (entry, index))
            .Where(p => p.entry.Kind == ConversationEntryKind.Turn
                && (p.index > lastCheckpoint || (replayFrom is { } from && p.entry.Id >= from)))
            .Select(p => p.entry)
            .ToList();
        return new ConversationReplay(string.IsNullOrWhiteSpace(summary) ? null : summary, turns);
    }

    /// <summary>The heads of turns that write their steps, by key, in the order they began.</summary>
    public Dictionary<string, ConversationTurnRecord> Heads { get; } = new(StringComparer.Ordinal);

    /// <summary>Every step written, in order.</summary>
    public List<TurnStep> Steps { get; } = new();

    /// <summary>Every result written, in order.</summary>
    public List<TurnResult> Results { get; } = new();

    /// <summary>The keys of the turns that ended, in order.</summary>
    public List<string> Ended { get; } = new();

    public Task AppendTurnStartAsync(string plugin, ConversationTurnRecord head, CancellationToken cancellationToken = default)
    {
        Heads[head.TurnKey!] = head with { Outcome = TurnOutcome.Unfinished, Tools = [] };
        return Task.CompletedTask;
    }

    public Task AppendTurnStepAsync(string plugin, TurnStep step, CancellationToken cancellationToken = default)
    {
        Steps.Add(step);
        return Task.CompletedTask;
    }

    public Task AppendTurnResultAsync(string plugin, TurnResult result, CancellationToken cancellationToken = default)
    {
        Results.Add(result);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UnfinishedConversation>> ListUnfinishedAsync(string plugin, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<UnfinishedConversation>>([]);

    public Task<UnfinishedTurn?> GetUnfinishedAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        var open = Heads.Values.LastOrDefault(h => h.ConversationId == conversationId && !Ended.Contains(h.TurnKey!));
        if (open is null)
            return Task.FromResult<UnfinishedTurn?>(null);

        var steps = Steps.Where(x => x.TurnKey == open.TurnKey).ToList();
        var results = Results.Where(x => x.TurnKey == open.TurnKey).Select(x => x.Call).ToList();
        var rounds = steps.Select(step => new TurnRound(
            step.Calls, results.Where(r => step.Calls.Any(c => c.Id == r.CallId)).ToList(), step.Thinking)).ToList();
        var record = open with { Tools = results, Iterations = steps.Count };
        return Task.FromResult<UnfinishedTurn?>(new UnfinishedTurn(
            open.TurnKey!, ConversationEntry.ForTurn(record) with { Id = -1 }, rounds, []));
    }

    public Task<int> InterruptUnfinishedAsync(
        string plugin, string conversationId, string? exceptKey = null,
        CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var head in Heads.Values.Where(h => h.ConversationId == conversationId && !Ended.Contains(h.TurnKey!) && h.TurnKey != exceptKey).ToList())
        {
            AppendTurnAsync(plugin, head with { Outcome = TurnOutcome.Interrupted, CompletedAt = DateTimeOffset.UtcNow }, cancellationToken);
            count++;
        }

        return Task.FromResult(count);
    }

    // The double keeps no writer, so only an interrupted last turn is a continuation here; the store's own tests cover the rest.
    public Task<ConversationEntry?> GetContinuationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        var last = _byConversation.TryGetValue((plugin, conversationId), out var entries)
            ? entries.LastOrDefault(e => e.Kind == ConversationEntryKind.Turn)
            : null;
        return Task.FromResult(last is { Turn.Outcome: TurnOutcome.Interrupted } ? last : null);
    }

    public Task<long> AppendTurnAsync(
        string plugin, ConversationTurnRecord turn, CancellationToken cancellationToken = default)
    {
        // The real store reads the steps back as the end's tools; the double does the same when it is written.
        if (turn.TurnKey is { } key)
        {
            Ended.Add(key);
            if (turn.Tools.Count == 0)
                turn = turn with { Tools = [.. Results.Where(r => r.TurnKey == key).Select(r => r.Call)] };
        }

        Turns.Add(turn);
        // Ids ascend across the whole log, like the real store's rowid — enough for a caller to tell one
        // turn from another, which is all the agent tests observe.
        var entry = ConversationEntry.ForTurn(turn) with { Id = ++_nextId };
        _entries.Add(entry);
        Track((plugin, turn.ConversationId), entry);
        return Task.FromResult(entry.Id);
    }

    private long _nextId;

    /// <summary>The verdict standing on each rated turn, keyed by turn id (latest-wins, like the store).</summary>
    public Dictionary<long, TurnFeedback?> Feedback { get; } = new();

    /// <summary>How each proposal ended, keyed by handle (latest-wins, like the store).</summary>
    public Dictionary<string, (string Status, string? Result)> Confirmations { get; } = new();

    public Task RecordConfirmationAsync(
        string plugin, string conversationId, string handle, string status, string? result,
        CancellationToken cancellationToken = default)
    {
        Confirmations[handle] = (status, result);
        return Task.CompletedTask;
    }

    public Task SupersedeTurnAsync(
        string plugin, string conversationId, string messageId, string byMessageId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<bool> SetTurnFeedbackAsync(
        string plugin, string conversationId, long turnId, TurnFeedbackRating? rating, string? note,
        CancellationToken cancellationToken = default)
    {
        // Mirror the real store's ownership check: an id that is not a turn of THIS conversation of THIS
        // plugin is refused, so a test can assert the guard without reaching for SQLite.
        var owned = _byConversation.TryGetValue((plugin, conversationId), out var entries)
            && entries.Any(e => e.Kind == ConversationEntryKind.Turn && e.Id == turnId);
        if (!owned) return Task.FromResult(false);

        Feedback[turnId] = rating is null ? null : new TurnFeedback(rating.Value, note, DateTimeOffset.UtcNow);
        return Task.FromResult(true);
    }

    /// <summary>The switches standing on each conversation, keyed by id.</summary>
    public Dictionary<string, ConversationPreferences> Preferences { get; } = new(StringComparer.Ordinal);

    public Task<ConversationPreferences> GetPreferencesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Preferences.TryGetValue(conversationId, out var p) ? p : ConversationPreferences.Unset);

    public async Task SetPreferencesAsync(
        string plugin, string conversationId, ConversationPreferences delta,
        CancellationToken cancellationToken = default)
    {
        // Mirror the real store: the write is a DELTA, so a null field leaves what stands rather than
        // clearing it.
        if (delta.Think is null)
            return;

        var standing = await GetPreferencesAsync(plugin, conversationId, cancellationToken);
        Preferences[conversationId] = new ConversationPreferences(delta.Think ?? standing.Think);
    }

    private readonly List<(string Plugin, string Key, MemoryReviewRecord Review)> _reviews = [];

    public Task RecordMemoryReviewAsync(
        string plugin, string conversationId, MemoryReviewRecord review, CancellationToken cancellationToken = default)
    {
        lock (_reviews) _reviews.Add((plugin, conversationId, review));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemoryReviewRecord>> ListMemoryReviewsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        lock (_reviews)
            return Task.FromResult<IReadOnlyList<MemoryReviewRecord>>(
                [.. _reviews.Where(r => r.Plugin == plugin && r.Key == conversationId).Select(r => r.Review)]);
    }

    public Task<int> CountAttendedTurnsSinceReviewAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        var turns = _byConversation.TryGetValue((plugin, conversationId), out var entries)
            ? entries.Where(e => e.Turn is { Outcome: TurnOutcome.Ok, Unattended: null })
            : [];
        return Task.FromResult(turns.Count());
    }

    private readonly List<(string Plugin, string Key, string Kind, object Payload, DateTimeOffset At)> _schedules = [];

    public Task AddScheduleAsync(string plugin, string conversationId, ScheduleSpec schedule, CancellationToken cancellationToken = default)
    {
        lock (_schedules) _schedules.Add((plugin, conversationId, "schedule", schedule, schedule.CreatedAt));
        return Task.CompletedTask;
    }

    public Task RemoveScheduleAsync(
        string plugin, string conversationId, string scheduleId, string by, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        lock (_schedules) _schedules.Add((plugin, conversationId, "removed", (scheduleId, by), at));
        return Task.CompletedTask;
    }

    public Task RecordScheduleRunAsync(string plugin, string conversationId, ScheduleRun run, CancellationToken cancellationToken = default)
    {
        lock (_schedules) _schedules.Add((plugin, conversationId, "run", run, run.At));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScheduleState>> ListSchedulesAsync(
        string? plugin, string? conversationId, CancellationToken cancellationToken = default)
    {
        lock (_schedules)
        {
            var mine = _schedules.Where(e => (plugin is null || e.Plugin == plugin) && (conversationId is null || e.Key == conversationId)).ToList();
            return Task.FromResult<IReadOnlyList<ScheduleState>>(
            [
                .. mine.Where(e => e.Kind == "schedule").Select(e =>
                {
                    var spec = (ScheduleSpec)e.Payload;
                    var gone = mine.FirstOrDefault(r => r.Kind == "removed" && r.Key == e.Key && (((string, string))r.Payload).Item1 == spec.Id);
                    return new ScheduleState(
                        e.Plugin, e.Key, spec,
                        gone.Kind is null ? null : gone.At, gone.Kind is null ? null : (((string, string))gone.Payload).Item2,
                        [.. mine.Where(r => r.Kind == "run" && r.Key == e.Key && ((ScheduleRun)r.Payload).ScheduleId == spec.Id).Select(r => (ScheduleRun)r.Payload)]);
                }),
            ]);
        }
    }

    private readonly List<(string Plugin, string ParentKey, SubagentSpec Spec)> _subagents = [];
    private readonly List<(string Plugin, string ChildKey, SubagentReport Report)> _subagentReports = [];

    public Task AddSubagentAsync(string plugin, string parentId, SubagentSpec spec, CancellationToken cancellationToken = default)
    {
        lock (_subagents) _subagents.Add((plugin, parentId, spec));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SubagentLink>> ListSubagentsAsync(
        string plugin, string? parentId, string? scopeKey, CancellationToken cancellationToken = default)
    {
        lock (_subagents)
            return Task.FromResult<IReadOnlyList<SubagentLink>>(
            [
                .. _subagents
                    .Where(e => e.Plugin == plugin && (parentId is null || e.ParentKey == parentId)
                        && (scopeKey is null || e.ParentKey.StartsWith(scopeKey + ":", StringComparison.Ordinal)))
                    .Select(e => new SubagentLink(e.ParentKey, e.Spec)),
            ]);
    }

    public async Task<SubagentLink?> FindSubagentAsync(string plugin, string childId, CancellationToken cancellationToken = default) =>
        (await ListSubagentsAsync(plugin, null, null, cancellationToken)).FirstOrDefault(l => l.Spec.ChildKey == childId);

    public Task RecordSubagentReportAsync(string plugin, string childId, SubagentReport report, CancellationToken cancellationToken = default)
    {
        lock (_subagents) _subagentReports.Add((plugin, childId, report));
        return Task.CompletedTask;
    }

    public Task<SubagentReport?> GetSubagentReportAsync(string plugin, string childId, CancellationToken cancellationToken = default)
    {
        lock (_subagents)
            return Task.FromResult<SubagentReport?>(_subagentReports.LastOrDefault(r => r.Plugin == plugin && r.ChildKey == childId).Report);
    }

    /// <summary>The conversations' own rules, newest change per permission, by conversation.</summary>
    public Dictionary<string, List<ConversationRuleState>> Rules { get; } = new();

    public Task<IReadOnlyList<ConversationRuleState>> GetRulesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationRuleState>>(
            Rules.TryGetValue(conversationId, out var rules) ? [.. rules] : []);

    private readonly List<(string Key, ConversationRuleState Change)> _ruleChanges = [];

    public Task<IReadOnlyList<ConversationRuleState>> ListRuleChangesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationRuleState>>([.. _ruleChanges.Where(c => c.Key == conversationId).Select(c => c.Change)]);

    public Task SetRuleAsync(
        string plugin, string conversationId, string permission, string title, bool allowed, DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        _ruleChanges.Add((conversationId, new ConversationRuleState(permission, title, allowed, at)));
        if (!Rules.TryGetValue(conversationId, out var rules))
            Rules[conversationId] = rules = [];
        rules.RemoveAll(r => r.Permission == permission);
        rules.Add(new ConversationRuleState(permission, title, allowed, at));
        return Task.CompletedTask;
    }

    public Task<bool> CreateConversationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        // Idempotent by existence, like the real store: a conversation that already holds entries is a
        // conversation, and re-creating it would claim a second beginning.
        if (_byConversation.ContainsKey((plugin, conversationId)))
            return Task.FromResult(false);
        _byConversation[(plugin, conversationId)] = new List<ConversationEntry>();
        return Task.FromResult(true);
    }

    public Task<BranchOutcome> CreateBranchAsync(
        string plugin, string parentId, string branchId, long? throughRecordId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("TestConversationStore does not branch; use SqliteConversationStore.");

    public Task<BranchSource?> GetBranchSourceAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<BranchSource?>(null);

    public Task<IReadOnlyList<string>> ListAncestorsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<bool> CanRewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("TestConversationStore does not rewind; use SqliteConversationStore.");

    public Task<RewindOutcome> RewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("TestConversationStore does not rewind; use SqliteConversationStore.");

    public Task<RewindState?> GetRewindAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<RewindState?>(null);

    public Task<IReadOnlyList<BranchListing>> ListBranchesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BranchListing>>([]);

    public Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, CancellationToken cancellationToken = default) =>
        AddCheckpointAsync(plugin, conversationId, summary, null, cancellationToken);

    public Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, long? replayFromTurnId,
        CancellationToken cancellationToken = default)
    {
        Checkpoints.Add(summary);
        var entry = ConversationEntry.ForCheckpoint(summary, DateTimeOffset.UtcNow, replayFromTurnId)
            with { Id = ++_nextId };
        _entries.Add(entry);
        Track((plugin, conversationId), entry);
        return Task.CompletedTask;
    }

    /// <summary>A checkpoint carrying nothing, exactly as the real store records one.</summary>
    public Task ResetAsync(string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        AddCheckpointAsync(plugin, conversationId, string.Empty, cancellationToken);

    public Task<string?> FindChangeConversationAsync(string plugin, string handle, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task SoftDeleteAsync(string plugin, string conversationId, CancellationToken cancellationToken = default)
    {
        _deleted.Add((plugin, conversationId));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The roll-up is a SQL derivation over the real log; this double exists to observe what the agent
    /// loop writes, so re-deriving it here would test the double rather than the store. Callers that
    /// need real numbers use <c>SqliteConversationStore</c> against a temp file.
    /// </summary>
    public Task<ConversationStats> GetStatsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("TestConversationStore does not derive statistics; use SqliteConversationStore.");

    private void Track((string Plugin, string Id) key, ConversationEntry entry)
    {
        _deleted.Remove(key);   // new content supersedes a prior soft-delete (a resume)
        if (!_byConversation.TryGetValue(key, out var list))
            _byConversation[key] = list = new List<ConversationEntry>();
        list.Add(entry);
    }

    /// <summary>The model-replay projection across all stored turns — the view the agent persists into.</summary>
    public IReadOnlyList<LlmMessage> Messages => Project(_entries, attributeSpeakers: false);

    public Task<int> RedactResultsAsync(
        string plugin, string conversationPrefix, string tool, string marker, string replacement,
        CancellationToken cancellationToken = default) => Task.FromResult(0);
}
