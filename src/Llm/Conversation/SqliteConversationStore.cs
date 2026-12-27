using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The canonical conversation history in a single SQLite file: an append-only log of per-turn deltas
/// and compaction checkpoints (<c>conversation_entries</c>). It is BOTH the model's continuity memory
/// and the durable, examinable record — never trimmed, never overwritten. Full history survives a
/// restart and is resumable by conversation id.
/// <para>
/// What the model replays is a projection (<see cref="GetModelContext"/>): the latest checkpoint
/// summary plus the turns after it, each shaped by <see cref="ModelContextProjection"/>. Compaction is non-destructive — it
/// appends a checkpoint, leaving prior turns intact. Each call opens a pooled connection; writes are
/// serialised through a process lock (SQLite is single-writer) while WAL lets reads run concurrently.
/// </para>
/// <para>
/// Every entry carries the plugin that owns its conversation, and every query is scoped to one, so
/// a conversation is the pair (plugin, conversation id). SQLite performs its work synchronously on
/// the calling thread; the async methods complete before they return and honour only a cancellation
/// requested before the call.
/// </para>
/// </summary>
public sealed partial class SqliteConversationStore : IConversationStore, IAttachmentStore
{
    private const string KindTurn = "turn";
    private const string KindCheckpoint = "checkpoint";
    // A soft-delete tombstone. A conversation whose newest tombstone out-ids its newest content entry is
    // hidden from ListConversations, but every turn STAYS in the log — the corpus is never destroyed.
    // Append-only and latest-wins: a later turn (a resume) is newer than the tombstone → it un-hides.
    private const string KindDeleted = "deleted";
    // The owner's verdict on ONE turn, carried as {turnId, rating, note} and resolved latest-wins — the
    // same append-only shape as the tombstone above. Re-rating and un-rating are both just appends, so a
    // rated turn's own record is never rewritten, and the corpus keeps the fact that a verdict changed.
    private const string KindFeedback = "feedback";
    // A turn taken over by the joined turn that answers the whole of an utterance the person went on with. Bookkeeping about
    // the conversation: the turn stays in the history and the replay leaves it out.
    private const string KindSuperseded = "superseded";
    // How a change ended, carried as {handle, status, result} and matched by handle to the recorded call
    // that made it when the history is read. Latest-wins, append-only, and bookkeeping like the verdict:
    // settling a change is not activity in the conversation.
    private const string KindConfirmation = "confirmation";
    // A per-conversation preference the next turn reads (thinking), carried as a DELTA and
    // resolved latest-wins per field — the same append-only shape as the tombstone and the verdict, so
    // setting one is an append and the log keeps the fact that it changed.
    private const string KindPreference = "preference";
    // A change to one of the conversation's own rules: a permission its turns may run without asking, allowed or
    // taken back, resolved latest-wins per permission. Bookkeeping about the conversation, as a preference is.
    private const string KindRule = "rule";
    // The name the person gave the conversation, the newest standing; a blank one gives back its first message's. Bookkeeping, as a
    // rule is.
    private const string KindNamed = "named";
    // A sub-agent of the conversation, made and each time it went idle or was stopped: the first is an entry of the
    // parent that names the child, the second an entry of the child. Entries that never change; bookkeeping about the
    // conversation, as a rule is.
    private const string KindSubagent = "subagent";
    private const string KindSubagentReport = "subagent-report";
    // What one memory review of the conversation did, written whether it wrote anything or not: the count of turns
    // that start the next one runs from the latest. Bookkeeping about the conversation, as a rule is.
    private const string KindReview = "review";
    // What a request of the conversation was sent without, to make room: the replay leaves it out in the same way until the
    // next checkpoint. Bookkeeping about the conversation, as a rule is.
    private const string KindCleared = "cleared";
    // A conversation brought into being before it holds a turn, so "start a fresh conversation" is
    // something the leaf DID rather than an id a client is holding on to. Content, not bookkeeping: it
    // is what makes an empty conversation exist and list.
    private const string KindCreated = "created";
    // A branch's first entry, carried as {parent, throughRecordId}: the conversation it was made from and
    // the last turn it keeps. Bookkeeping about the conversation, not activity in it, so a branch lists
    // only once it holds a turn of its own.
    private const string KindBranched = "branched";
    // A rewind of the conversation, carried as { throughRecordId }: the last turn it keeps. Every turn, checkpoint and step
    // after the cut that precedes the entry is skipped by a read and stays in the log. Bookkeeping about the conversation.
    private const string KindRewound = "rewound";
    // The first entry of a turn that writes its steps as it runs: the turn's prompt, attachments and the rest of
    // its record that is known before it ends, carrying the turn's key. A turn with a head and no end is
    // unfinished.
    private const string KindStarted = "started";
    // A model response that called tools, and one call's result, each under the turn's key. The turn's end is
    // a `turn` entry with the same key whose tools are the results written here.
    private const string KindStep = "step";
    private const string KindResult = "result";
    // A `moved` entry is bookkeeping, never activity: a read skips it and a listing does not count it.
    private const string KindMoved = "moved";

    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    // The answer a call that was never seen answered is read as (ConversationOptions).
    private readonly string _cutCallNote;
    private readonly string _databasePath;
    // SQLite is single-writer; serialise writes so concurrent turns never hit "database is locked".
    private readonly object _writeGate = new();

    /// <param name="options">Where the database stands.</param>
    /// <param name="clock">The clock entries are dated by.</param>
    /// <param name="index">The index of what was said, kept in step with the log; null keeps none.</param>
    public SqliteConversationStore(IOptions<ConversationOptions> options, TimeProvider? clock = null, ITurnIndex? index = null)
    {
        _index = index;
        _clock = clock ?? TimeProvider.System;
        var value = options.Value;
        _cutCallNote = value.CutCallNote;

        _databasePath = DatabasePathOf(value);

        var directory = Path.GetDirectoryName(Path.GetFullPath(_databasePath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate, // created on first open if missing
            DefaultTimeout = 5,                     // wait briefly under a transient writer lock
        }.ToString();

        Initialize();
    }

    /// <summary>
    /// The file the stores share. A configured path wins; otherwise it is beside the host binary so the
    /// stores always have a home (the deployed service points this at its state directory via
    /// <c>Conversation:DatabasePath</c>).
    /// </summary>
    internal static string DatabasePathOf(ConversationOptions options) =>
        string.IsNullOrWhiteSpace(options.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : options.DatabasePath;

    private void Initialize()
    {
        using var connection = Open();
        StoreSchema.Ensure(connection, _databasePath);
        CreateTables(connection);
    }

    // WAL: durable across restarts and lets a read run while a write is in flight. The schema is
    // idempotent (CREATE IF NOT EXISTS) — the store's "EnsureCreated".
    internal static void CreateTables(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS conversation_entries (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                plugin        TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                kind            TEXT    NOT NULL,
                created_at      TEXT    NOT NULL,
                payload         TEXT    NOT NULL,
                replay_from     INTEGER
            );
            CREATE INDEX IF NOT EXISTS ix_conversation
                ON conversation_entries (plugin, conversation_id, id);
            -- What a conversation holds of one kind: its turns, and the few entries that say what became of them.
            CREATE INDEX IF NOT EXISTS ix_conversation_kind
                ON conversation_entries (plugin, conversation_id, kind, id);
            CREATE INDEX IF NOT EXISTS ix_conversation_subagent
                ON conversation_entries (plugin, json_extract(payload, '$.childKey')) WHERE kind = 'subagent';
            -- The entries that carry a turn's key, found by it. The kinds whose payload is not JSON stay out, so a
            -- write of theirs never evaluates the key; a query that uses the index repeats the predicate.
            CREATE INDEX IF NOT EXISTS ix_conversation_turn_key
                ON conversation_entries (plugin, conversation_id, json_extract(payload, '$.turnKey'))
                WHERE kind IN ('started', 'step', 'result', 'turn');
            CREATE TABLE IF NOT EXISTS attachments (
                plugin          TEXT    NOT NULL,
                id              TEXT    NOT NULL,
                owner           TEXT    NOT NULL,
                conversation_id TEXT,
                kind            TEXT    NOT NULL,
                name            TEXT    NOT NULL,
                mime            TEXT    NOT NULL,
                size            INTEGER NOT NULL,
                created_at      TEXT    NOT NULL,
                bytes           BLOB    NOT NULL,
                PRIMARY KEY (plugin, id)
            );
            CREATE INDEX IF NOT EXISTS ix_attachments_unused
                ON attachments (created_at) WHERE conversation_id IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    // A conversation belongs to a plugin; an empty one would file a transcript under nobody, where
    // it could never be listed or read back by the product that held it.
    private static string Required(string plugin) =>
        string.IsNullOrWhiteSpace(plugin)
            ? throw new ArgumentException("A conversation needs the plugin it belongs to.", nameof(plugin))
            : plugin;

    // The store's work is synchronous, so a call completes before it returns. A failure is carried on
    // the returned task, as an async method would carry it, rather than thrown at the call site.
    private static Task<T> Complete<T>(CancellationToken cancellationToken, Func<T> work)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        try
        {
            return Task.FromResult(work());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private static Task Complete(CancellationToken cancellationToken, Action work)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        try
        {
            work();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    public Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string plugin, string scopeKey, bool includeDeleted = false, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListConversations(Required(plugin), scopeKey, includeDeleted));

    public Task<IReadOnlyList<ConversationSummary>> ListAllConversationsAsync(
        string plugin, bool includeDeleted = true, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListConversations(Required(plugin), null, includeDeleted));

    public Task<IReadOnlyList<ConversationEntry>> ListTurnsAsync(
        string plugin, DateTimeOffset? from = null, DateTimeOffset? until = null, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListTurns(Required(plugin), from, until));

    public Task<IReadOnlyList<ConversationActor>> ListActorsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListActors(Required(plugin), surfacePrefix));

    public Task<ConversationStats> GetStatsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetStats(Required(plugin), surfacePrefix));

    public Task<IReadOnlyList<ConversationEntry>> GetHistoryAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<ConversationEntry>>(
            cancellationToken, () => LoadEntries(Required(plugin), conversationId));

    public Task<IReadOnlyList<LlmMessage>> GetModelContextAsync(
        string plugin, string conversationId, bool attributeSpeakers = false,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetModelContext(Required(plugin), conversationId, attributeSpeakers));

    public Task<long> AppendTurnAsync(
        string plugin, ConversationTurnRecord turn, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => InsertTurn(
            Required(plugin), turn.ConversationId, turn.CompletedAt,
            JsonSerializer.Serialize(turn, StoreJsonContext.Default.ConversationTurnRecord)));

    public Task AppendTurnStartAsync(
        string plugin, ConversationTurnRecord head, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Insert(
            Required(plugin), head.ConversationId, KindStarted, head.StartedAt,
            JsonSerializer.Serialize(
                head with { Outcome = TurnOutcome.Unfinished, Tools = [], Final = null, Usage = null, Error = null },
                StoreJsonContext.Default.ConversationTurnRecord)));

    public Task AppendTurnStepAsync(string plugin, TurnStep step, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Insert(
            Required(plugin), step.ConversationId, KindStep, step.At,
            JsonSerializer.Serialize(step, StoreJsonContext.Default.TurnStep)));

    public Task AppendTurnResultAsync(string plugin, TurnResult result, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Insert(
            Required(plugin), result.ConversationId, KindResult, result.At,
            JsonSerializer.Serialize(result, StoreJsonContext.Default.TurnResult)));

    public Task<UnfinishedTurn?> GetUnfinishedAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetUnfinished(Required(plugin), conversationId));

    public Task<IReadOnlyList<UnfinishedConversation>> ListUnfinishedAsync(string plugin, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListUnfinished(Required(plugin)));

    public Task<int> InterruptUnfinishedAsync(
        string plugin, string conversationId, string? exceptKey = null,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => InterruptUnfinished(Required(plugin), conversationId, exceptKey));

    public Task<ConversationEntry?> GetContinuationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Continuation(Required(plugin), conversationId));

    public Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
            Insert(Required(plugin), conversationId, KindCheckpoint, _clock.GetUtcNow(), summary));

    public Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, long? replayFromTurnId,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
            Insert(Required(plugin), conversationId, KindCheckpoint, _clock.GetUtcNow(), summary, replayFromTurnId));

    public Task<ConversationReplay> GetReplayAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetReplay(Required(plugin), conversationId));

    public Task ResetAsync(string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        // A checkpoint carrying nothing. Compaction folds the history into a summary and replays that;
        // this folds it into silence — the same boundary, the same append, and one code path deciding
        // where a replay begins.
        Complete(cancellationToken, () =>
            Insert(Required(plugin), conversationId, KindCheckpoint, _clock.GetUtcNow(), string.Empty));

    public Task SoftDeleteAsync(string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        // Append-only tombstone: hides the conversation from ListConversations while keeping every turn
        // in the log. The payload is empty — the marker's kind and position (newest id) are all that matter.
        // What an index holds of the conversation goes with it.
        Complete(cancellationToken, () => InsertIndexed(
            Required(plugin), conversationId, KindDeleted, _clock.GetUtcNow(), string.Empty,
            (index, connection, transaction, _) => index.Deleted(connection, transaction, plugin, conversationId)));

    public Task SupersedeTurnAsync(
        string plugin, string conversationId, string messageId, string byMessageId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => InsertIndexed(
            Required(plugin), conversationId, KindSuperseded, _clock.GetUtcNow(),
            JsonSerializer.Serialize(new SupersededPayload(messageId, byMessageId), StoreJsonContext.Default.SupersededPayload),
            (index, connection, transaction, _) => index.Superseded(connection, transaction, plugin, conversationId, messageId)));

    public Task<bool> SetTurnFeedbackAsync(
        string plugin, string conversationId, long turnId, TurnFeedbackRating? rating, string? note,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => SetTurnFeedback(Required(plugin), conversationId, turnId, rating, note));

    public Task RecordConfirmationAsync(
        string plugin, string conversationId, string handle, string status, string? result,
        CancellationToken cancellationToken = default) =>
        // Not checked against the recorded calls: the turn that made the change may still be running,
        // so its record does not exist yet. An entry no call matches is read by nothing.
        // A decision on a call a branch inherits is recorded under the conversation that made the call.
        Complete(cancellationToken, () => Insert(
            Required(plugin), HomeOfHandle(plugin, conversationId, handle, upTo: null) ?? conversationId,
            KindConfirmation, _clock.GetUtcNow(),
            JsonSerializer.Serialize(new ConfirmationPayload(handle, status, result), StoreJsonContext.Default.ConfirmationPayload)));

    public Task<string?> FindChangeConversationAsync(string plugin, string handle, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => FindChangeConversation(Required(plugin), handle));

    public Task<ConversationPreferences> GetPreferencesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetPreferences(Required(plugin), conversationId));

    public Task<IReadOnlyList<ConversationRuleState>> GetRulesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => GetRules(Required(plugin), conversationId));

    public Task<IReadOnlyList<ConversationRuleState>> ListRuleChangesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListRuleChanges(Required(plugin), conversationId));

    public Task SetRuleAsync(
        string plugin, string conversationId, string permission, string title, bool allowed, DateTimeOffset at,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindRule, at,
                JsonSerializer.Serialize(new RulePayload(permission, title, allowed), StoreJsonContext.Default.RulePayload));
        });

    public Task<bool> NameAsync(
        string plugin, string conversationId, string title, DateTimeOffset at, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using (var connection = Open())
            {
                if (IsGone(connection, Required(plugin), conversationId))
                    return false;
            }

            Insert(plugin, conversationId, KindNamed, at, JsonSerializer.Serialize(new NamePayload(ConversationTitle.Shorten(title)), StoreJsonContext.Default.NamePayload));
            return true;
        });

    public Task SetPreferencesAsync(
        string plugin, string conversationId, ConversationPreferences delta,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => SetPreferences(Required(plugin), conversationId, delta));

    public Task<bool> CreateConversationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => CreateConversation(Required(plugin), conversationId));

    public Task<BranchOutcome> CreateBranchAsync(
        string plugin, string parentId, string branchId, long? throughRecordId,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => CreateBranch(Required(plugin), parentId, branchId, throughRecordId));

    public Task<BranchSource?> GetBranchSourceAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => OriginOf(Required(plugin), conversationId));

    public Task<IReadOnlyList<string>> ListAncestorsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListAncestors(Required(plugin), conversationId));

    public Task<IReadOnlyList<BranchListing>> ListBranchesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListBranches(Required(plugin), conversationId));

    // The actor namespace of a conversation id: everything up to its SECOND ':' — {surface}:{user} —
    // or the whole id when it carries no chat segment (the bare per-user conversation). Derived from
    // the ids themselves because the store holds no user table, and inventing one would create a
    // second source of truth for who exists. Expects a $surface parameter; instr() returns 0 when the
    // remainder has no ':', which is the no-chat-segment case.
    private const string ActorSql =
        """
        $surface || ':' || (
            CASE WHEN instr(substr(conversation_id, length($surface) + 2), ':') = 0
                 THEN substr(conversation_id, length($surface) + 2)
                 ELSE substr(conversation_id, length($surface) + 2,
                             instr(substr(conversation_id, length($surface) + 2), ':') - 1)
            END)
        """;

    // A verdict, a preference and the end of a change are all bookkeeping ABOUT a conversation, not
    // activity IN it, so every aggregate that treats an entry as the conversation happening has to skip
    // them: rating an old chat — or flipping its thinking switch, or undoing a change — must not bump
    // it to the top of its owner's list, and none of them must out-id a tombstone and resurrect a hidden chat.
    // The three schedule kinds are entries a stored conversation may hold that nothing reads.
    private const string NotBookkeepingSql = "kind NOT IN ($feedback, $preference, 'confirmation', 'branched', 'rewound', 'moved', 'rule', 'named', 'schedule', 'schedule-removed', 'schedule-run', 'subagent', 'subagent-report', 'review', 'superseded', 'cleared')";

    // Whether an id holds anything but bookkeeping. Flipping a switch on a chat that was never started
    // writes a preference and nothing else, and such an id is not a conversation: it has no beginning
    // and no activity, so every aggregate over the log has to skip it rather than report one whose
    // timestamps are null. Grouped queries carry this in their HAVING.
    private const string HasContentSql =
        $"MAX(CASE WHEN {NotBookkeepingSql} THEN id ELSE 0 END) > 0";

    // The verdict that stands for each rated turn: the newest feedback row per turn id, since re-rating
    // appends rather than rewrites. A cleared verdict is the newest row too and carries a null rating,
    // which is how un-rating resolves back to "no verdict". Turn ids are log-wide unique, so partitioning
    // by the id alone is enough. Expects $feedback and $plugin plus a scope predicate supplied by the
    // caller.
    private const string LatestVerdictSql =
        """
        SELECT conversation_id,
               json_extract(payload, '$.turnId') AS turn_id,
               json_extract(payload, '$.rating') AS rating,
               json_extract(payload, '$.note')   AS note,
               created_at                        AS rated_at,
               ROW_NUMBER() OVER (PARTITION BY json_extract(payload, '$.turnId') ORDER BY id DESC) AS rn
        FROM conversation_entries
        WHERE kind = $feedback AND plugin = $plugin
        """;

    private IReadOnlyList<ConversationSummary> ListConversations(string plugin, string? scopeKey, bool includeDeleted)
    {
        // Match the scope key itself (the bare per-user conversation) OR its ":"-children (per-chat ids).
        // scopeKey is surface:userId — neither segment carries a LIKE wildcard (% or _), so the pattern
        // is literal-safe without an ESCAPE clause. No scope key matches every conversation of the plugin.
        var childPattern = scopeKey is null ? "%" : scopeKey + ":%";
        scopeKey ??= string.Empty;

        using var connection = Open();

        // One row per conversation: bounds, turn count, per-outcome tallies, and whether it is
        // soft-deleted. SUM(kind='turn') counts turns, excluding checkpoints; the outcome tallies read
        // the stored payload through json_extract (the payload IS the turn record, so no column and no
        // migration is needed for a field it already carries). Ordered most-recently-active first so
        // the surface's list reads newest-down.
        var summaries = new List<(string Id, DateTimeOffset Created, DateTimeOffset Last, int Turns,
            bool Deleted, int Errors, int CapHits, int Empties, string? Display, bool? Think)>();
        using (var agg = connection.CreateCommand())
        {
            // The newest entry that said anything about one switch — the same latest-non-null-wins fold
            // GetPreferences does, expressed in SQL so a listing answers for every conversation in the
            // one pass. A delta says nothing about the switch it leaves null, so those rows are skipped
            // rather than read as "off".
            static string StandingSwitch(string field) =>
                $"""
                (SELECT json_extract(p.payload, '$.{field}')
                 FROM conversation_entries p
                 WHERE p.plugin = $plugin
                   AND p.conversation_id = conversation_entries.conversation_id
                   AND p.kind = $preference
                   AND json_extract(p.payload, '$.{field}') IS NOT NULL
                 ORDER BY p.id DESC LIMIT 1)
                """;

            // Soft-deleted = the newest tombstone out-ids every content (turn/checkpoint) entry. A
            // resuming turn is newer than the tombstone → not deleted (latest-entry-wins). A
            // tombstone-only id (no content at all) counts as deleted. The owner's own list filters
            // these out; a review listing keeps them and flags each one.
            const string DeletedExpr =
                $"""
                MAX(CASE WHEN kind = $deleted THEN id ELSE 0 END)
                    > MAX(CASE WHEN kind <> $deleted AND {NotBookkeepingSql} THEN id ELSE 0 END)
                """;
            agg.CommandText =
                $"""
                SELECT conversation_id,
                       MIN(CASE WHEN {NotBookkeepingSql} THEN created_at END) AS created,
                       -- Hiding a conversation is not activity in it; an id holding nothing but its
                       -- tombstone has no other time to report.
                       COALESCE(
                           MAX(CASE WHEN {NotBookkeepingSql} AND kind <> $deleted THEN created_at END),
                           MAX(CASE WHEN {NotBookkeepingSql} THEN created_at END)) AS last,
                       SUM(CASE WHEN kind = $turn THEN 1 ELSE 0 END) AS turns,
                       {DeletedExpr} AS is_deleted,
                       SUM(CASE WHEN kind = $turn AND json_extract(payload, '$.outcome') = 'error'
                                THEN 1 ELSE 0 END) AS errors,
                       SUM(CASE WHEN kind = $turn AND json_extract(payload, '$.outcome') = 'capHit'
                                THEN 1 ELSE 0 END) AS cap_hits,
                       SUM(CASE WHEN kind = $turn AND json_extract(payload, '$.outcome') = 'empty'
                                THEN 1 ELSE 0 END) AS empties,
                       -- The newest name any turn recorded; null when none carries one.
                       (SELECT json_extract(n.payload, '$.userDisplay')
                        FROM conversation_entries n
                        WHERE n.plugin = $plugin
                          AND n.conversation_id = conversation_entries.conversation_id
                          AND n.kind IN ($turn, $started)
                          AND json_extract(n.payload, '$.userDisplay') IS NOT NULL
                        ORDER BY n.id DESC LIMIT 1) AS display,
                       {StandingSwitch("think")} AS think
                FROM conversation_entries
                WHERE plugin = $plugin AND (conversation_id = $scope OR conversation_id LIKE $child)
                GROUP BY conversation_id
                HAVING ({HasContentSql}) AND ($includeDeleted OR NOT ({DeletedExpr}))
                ORDER BY last DESC;
                """;
            agg.Parameters.AddWithValue("$plugin", plugin);
            agg.Parameters.AddWithValue("$turn", KindTurn);
            agg.Parameters.AddWithValue("$started", KindStarted);
            agg.Parameters.AddWithValue("$deleted", KindDeleted);
            agg.Parameters.AddWithValue("$feedback", KindFeedback);
            agg.Parameters.AddWithValue("$preference", KindPreference);
            agg.Parameters.AddWithValue("$scope", scopeKey);
            agg.Parameters.AddWithValue("$child", childPattern);
            agg.Parameters.AddWithValue("$includeDeleted", includeDeleted ? 1 : 0);
            using var reader = agg.ExecuteReader();
            while (reader.Read())
            {
                summaries.Add((
                    reader.GetString(0),
                    DateTimeOffset.Parse(reader.GetString(1)),
                    DateTimeOffset.Parse(reader.GetString(2)),
                    reader.GetInt32(3),
                    reader.GetInt64(4) != 0,
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9) != 0));
            }
        }

        // Per conversation, the first prompt with words in it → the title: a message that was only
        // attachments names nothing. Pull only that turn's payload (one small-ish row each) rather than
        // the whole transcript: the lowest id of kind='turn' whose prompt is not blank.
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var firsts = connection.CreateCommand())
        {
            firsts.CommandText =
                $"""
                SELECT e.conversation_id, e.payload
                FROM conversation_entries e
                JOIN (
                    SELECT conversation_id, MIN(id) AS first_turn_id
                    FROM conversation_entries c
                    WHERE kind IN ($turn, $started) AND plugin = $plugin
                      AND (conversation_id = $scope OR conversation_id LIKE $child)
                      AND TRIM(COALESCE(json_extract(payload, '$.userPrompt'), '')) <> ''
                      AND {NotRewoundSql("c")}
                    GROUP BY conversation_id
                ) f ON e.id = f.first_turn_id;
                """;
            firsts.Parameters.AddWithValue("$plugin", plugin);
            firsts.Parameters.AddWithValue("$turn", KindTurn);
            firsts.Parameters.AddWithValue("$started", KindStarted);
            firsts.Parameters.AddWithValue("$scope", scopeKey);
            firsts.Parameters.AddWithValue("$child", childPattern);
            using var reader = firsts.ExecuteReader();
            while (reader.Read())
            {
                var turn = JsonSerializer.Deserialize(
                    reader.GetString(1), StoreJsonContext.Default.ConversationTurnRecord);
                if (turn is not null)
                    titles[reader.GetString(0)] = turn.UserPrompt;
            }
        }

        // The name the person gave it, where they gave one.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var named = connection.CreateCommand())
        {
            named.CommandText =
                """
                SELECT conversation_id, json_extract(payload, '$.title') FROM conversation_entries
                WHERE kind = $named AND plugin = $plugin AND (conversation_id = $scope OR conversation_id LIKE $child)
                ORDER BY id;
                """;
            named.Parameters.AddWithValue("$named", KindNamed);
            named.Parameters.AddWithValue("$plugin", plugin);
            named.Parameters.AddWithValue("$scope", scopeKey);
            named.Parameters.AddWithValue("$child", childPattern);
            using var reader = named.ExecuteReader();
            while (reader.Read())
                names[reader.GetString(0)] = reader.GetString(1);
        }

        // Per conversation, how many turns their owner marked as unhelpful — what makes a conversation
        // worth reading in a review listing. Counted from the verdict that STANDS for each turn, so a
        // thumbs-down later changed to a thumbs-up (or cleared) stops counting.
        var negatives = new Dictionary<string, int>(StringComparer.Ordinal);
        var positives = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var verdicts = connection.CreateCommand())
        {
            verdicts.CommandText =
                $"""
                SELECT conversation_id, rating, COUNT(*)
                FROM ({LatestVerdictSql} AND (conversation_id = $scope OR conversation_id LIKE $child))
                WHERE rn = 1 AND rating IN ('up', 'down')
                GROUP BY conversation_id, rating;
                """;
            verdicts.Parameters.AddWithValue("$plugin", plugin);
            verdicts.Parameters.AddWithValue("$feedback", KindFeedback);
            verdicts.Parameters.AddWithValue("$scope", scopeKey);
            verdicts.Parameters.AddWithValue("$child", childPattern);
            using var reader = verdicts.ExecuteReader();
            while (reader.Read())
                (reader.GetString(1) == "down" ? negatives : positives)[reader.GetString(0)] = reader.GetInt32(2);
        }

        // Where each branch in the listing came from.
        var origins = new Dictionary<string, BranchSource>(StringComparer.Ordinal);
        using (var branched = connection.CreateCommand())
        {
            branched.CommandText =
                """
                SELECT conversation_id, payload FROM conversation_entries
                WHERE kind = 'branched' AND plugin = $plugin
                  AND (conversation_id = $scope OR conversation_id LIKE $child);
                """;
            branched.Parameters.AddWithValue("$plugin", plugin);
            branched.Parameters.AddWithValue("$scope", scopeKey);
            branched.Parameters.AddWithValue("$child", childPattern);
            var found = new List<(string Id, BranchPayload Payload)>();
            using (var reader = branched.ExecuteReader())
                while (reader.Read())
                    if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.BranchPayload) is { } payload)
                        found.Add((reader.GetString(0), payload));
            foreach (var (id, payload) in found)
                origins[id] = new BranchSource(
                    payload.Parent, payload.ThroughRecordId,
                    TitleOf(connection, plugin, payload.Parent), IsGone(connection, plugin, payload.Parent));
        }

        return summaries.Select(s => new ConversationSummary
        {
            BranchedFrom = origins.TryGetValue(s.Id, out var origin) ? origin : null,
            ConversationId = s.Id,
            Title = ConversationTitle.For(
                names.TryGetValue(s.Id, out var name) && name.Length > 0 ? name : titles.TryGetValue(s.Id, out var t) ? t : null),
            Named = names.TryGetValue(s.Id, out var given) && given.Length > 0,
            CreatedAt = s.Created,
            LastActivityAt = s.Last,
            TurnCount = s.Turns,
            UserDisplay = s.Display,
            Deleted = s.Deleted,
            ErrorTurns = s.Errors,
            CapHitTurns = s.CapHits,
            EmptyTurns = s.Empties,
            NegativeTurns = negatives.TryGetValue(s.Id, out var n) ? n : 0,
            PositiveTurns = positives.TryGetValue(s.Id, out var p) ? p : 0,
            Preferences = new ConversationPreferences(s.Think),
        }).ToList();
    }

    private IReadOnlyList<ConversationActor> ListActors(string plugin, string surfacePrefix)
    {
        // The actor namespace is the id up to its SECOND ':' — {surface}:{user} — or the whole id when
        // it has no chat segment (the bare per-user conversation). Derived in SQL from the ids
        // themselves: the store holds no user table, and inventing one would mean a second source of
        // truth for who exists.
        var surface = surfacePrefix.TrimEnd(':');
        var pattern = surface + ":%";

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        // Per conversation first (deleted-ness is a per-conversation property — the newest tombstone
        // out-idding every content entry), then rolled up per actor. Doing it in one pass would count
        // a tombstone as if it were the conversation's state rather than the id's.
        cmd.CommandText =
            $"""
            WITH per_conversation AS (
                SELECT {ActorSql} AS actor,
                       conversation_id,
                       MIN(CASE WHEN {NotBookkeepingSql} THEN created_at END) AS created,
                       MAX(CASE WHEN {NotBookkeepingSql} THEN created_at END) AS last,
                       SUM(CASE WHEN kind = $turn THEN 1 ELSE 0 END) AS turns,
                       MAX(CASE WHEN kind = $deleted THEN id ELSE 0 END)
                           > MAX(CASE WHEN kind <> $deleted AND {NotBookkeepingSql} THEN id ELSE 0 END) AS is_deleted
                FROM conversation_entries
                WHERE plugin = $plugin AND (conversation_id = $surface OR conversation_id LIKE $pattern)
                GROUP BY conversation_id
                HAVING {HasContentSql}
            )
            SELECT actor,
                   COUNT(*) AS conversations,
                   SUM(is_deleted) AS deleted,
                   SUM(turns) AS turns,
                   MIN(created) AS first_at,
                   MAX(last) AS last_at,
                   (SELECT json_extract(n.payload, '$.userDisplay')
                    FROM conversation_entries n
                    WHERE n.plugin = $plugin
                      AND (n.conversation_id = per_conversation.actor
                           OR n.conversation_id LIKE per_conversation.actor || ':%')
                      AND n.kind IN ($turn, $started)
                      AND json_extract(n.payload, '$.userDisplay') IS NOT NULL
                    ORDER BY n.id DESC LIMIT 1) AS display
            FROM per_conversation
            GROUP BY actor
            ORDER BY last_at DESC;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$turn", KindTurn);
        cmd.Parameters.AddWithValue("$started", KindStarted);
        cmd.Parameters.AddWithValue("$deleted", KindDeleted);
        cmd.Parameters.AddWithValue("$feedback", KindFeedback);
        cmd.Parameters.AddWithValue("$preference", KindPreference);
        cmd.Parameters.AddWithValue("$surface", surface);
        cmd.Parameters.AddWithValue("$pattern", pattern);

        var actors = new List<ConversationActor>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var actor = reader.GetString(0);
            // actor is "{surface}:{user}"; the user segment is everything past the surface + ':'.
            var userId = actor.Length > surface.Length + 1 ? actor[(surface.Length + 1)..] : string.Empty;
            actors.Add(new ConversationActor
            {
                Surface = surface,
                UserId = userId,
                UserDisplay = reader.IsDBNull(6) ? null : reader.GetString(6),
                ConversationCount = reader.GetInt32(1),
                DeletedCount = reader.GetInt32(2),
                TurnCount = reader.GetInt32(3),
                FirstActivityAt = DateTimeOffset.Parse(reader.GetString(4)),
                LastActivityAt = DateTimeOffset.Parse(reader.GetString(5)),
            });
        }

        return actors;
    }

    private ConversationStats GetStats(string plugin, string surfacePrefix)
    {
        var surface = surfacePrefix.TrimEnd(':');
        var pattern = surface + ":%";

        using var connection = Open();

        // ── Conversation-level shape: how many, how many hidden, how many distinct actors. Same
        // per-conversation-then-roll-up split as ListActors, and for the same reason: deleted-ness is a
        // property of the id's newest entry, so collapsing both levels into one pass would count a
        // tombstone as though it were the conversation's own state.
        int conversations = 0, deleted = 0, actors = 0;
        using (var shape = connection.CreateCommand())
        {
            shape.CommandText =
                $"""
                WITH per_conversation AS (
                    SELECT conversation_id,
                           {ActorSql} AS actor,
                           MAX(CASE WHEN kind = $deleted THEN id ELSE 0 END)
                               > MAX(CASE WHEN kind <> $deleted AND {NotBookkeepingSql} THEN id ELSE 0 END) AS is_deleted
                    FROM conversation_entries
                    WHERE plugin = $plugin AND (conversation_id = $surface OR conversation_id LIKE $pattern)
                    GROUP BY conversation_id
                    HAVING {HasContentSql}
                )
                SELECT COUNT(*), SUM(is_deleted), COUNT(DISTINCT actor) FROM per_conversation;
                """;
            shape.Parameters.AddWithValue("$plugin", plugin);
            shape.Parameters.AddWithValue("$deleted", KindDeleted);
            shape.Parameters.AddWithValue("$feedback", KindFeedback);
            shape.Parameters.AddWithValue("$preference", KindPreference);
            shape.Parameters.AddWithValue("$surface", surface);
            shape.Parameters.AddWithValue("$pattern", pattern);
            using var reader = shape.ExecuteReader();
            if (reader.Read())
            {
                conversations = reader.GetInt32(0);
                deleted = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                actors = reader.GetInt32(2);
            }
        }

        // ── One row per turn, with the scalars the roll-up needs pulled straight out of the payload.
        // Durations and percentiles are finished in memory: SQLite has no percentile aggregate, and the
        // ordered lists are needed anyway. Bounded by the corpus, which is the same bound ListActors
        // already accepts — when it stops holding, the fix is a cursor here, not a schema change.
        var durations = new List<long>();
        var iterations = new List<int>();
        var contextPercents = new List<double>();
        var windows = new HashSet<int>();
        int turns = 0, ok = 0, error = 0, capHit = 0, cancelled = 0, empty = 0, unrecorded = 0, thinking = 0, toolless = 0;
        var byPrompt = new Dictionary<string, (int Turns, int Ok, List<long> Durations, int Rated, int Negative)>(StringComparer.Ordinal);
        var byDay = new SortedDictionary<string, int>(StringComparer.Ordinal);
        // A prompt hash is nullable, and a dictionary cannot key on null — this stands in for "no hash
        // recorded" and is mapped back to null on the way out.
        const string NoHash = "\0none";

        // The verdict standing on each rated turn, read BEFORE the turns themselves so the per-turn pass
        // can attribute each one to its prompt-version bucket in the same sweep. Only judged turns appear
        // here: an unrated turn is absent, never a neutral entry.
        var verdicts = new Dictionary<long, (TurnFeedbackRating Rating, string? Note, DateTimeOffset At, string ConversationId)>();
        using (var judged = connection.CreateCommand())
        {
            judged.CommandText =
                $"""
                SELECT turn_id, rating, note, rated_at, conversation_id
                FROM ({LatestVerdictSql} AND (conversation_id = $surface OR conversation_id LIKE $pattern))
                WHERE rn = 1 AND rating IS NOT NULL;
                """;
            judged.Parameters.AddWithValue("$plugin", plugin);
            judged.Parameters.AddWithValue("$feedback", KindFeedback);
            judged.Parameters.AddWithValue("$surface", surface);
            judged.Parameters.AddWithValue("$pattern", pattern);
            using var reader = judged.ExecuteReader();
            while (reader.Read())
            {
                verdicts[reader.GetInt64(0)] = (
                    reader.GetString(1) == "down" ? TurnFeedbackRating.Down : TurnFeedbackRating.Up,
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3)),
                    reader.GetString(4));
            }
        }

        int ratedTurns = 0, positiveTurns = 0, negativeTurns = 0;
        var notes = new List<FeedbackNote>();

        using (var perTurn = connection.CreateCommand())
        {
            perTurn.CommandText =
                $"""
                SELECT json_extract(payload, '$.outcome'),
                       json_extract(payload, '$.iterations'),
                       json_extract(payload, '$.think'),
                       json_extract(payload, '$.systemPromptHash'),
                       json_extract(payload, '$.startedAt'),
                       json_extract(payload, '$.completedAt'),
                       json_extract(payload, '$.usage.usedTokens'),
                       json_extract(payload, '$.usage.contextWindow'),
                       json_array_length(payload, '$.tools')
                           + CASE WHEN json_extract(payload, '$.turnKey') IS NULL THEN 0 ELSE
                               (SELECT COUNT(*) FROM conversation_entries r
                                WHERE r.plugin = e.plugin AND r.conversation_id = e.conversation_id
                                  AND r.kind IN ('started', 'step', 'result', 'turn') AND r.kind = $result
                                  AND json_extract(r.payload, '$.turnKey') = json_extract(e.payload, '$.turnKey'))
                             END,
                       id,
                       json_extract(payload, '$.userPrompt')
                FROM conversation_entries e
                WHERE kind = $turn AND plugin = $plugin
                  AND (conversation_id = $surface OR conversation_id LIKE $pattern);
                """;
            perTurn.Parameters.AddWithValue("$plugin", plugin);
            perTurn.Parameters.AddWithValue("$turn", KindTurn);
            perTurn.Parameters.AddWithValue("$result", KindResult);
            perTurn.Parameters.AddWithValue("$surface", surface);
            perTurn.Parameters.AddWithValue("$pattern", pattern);
            using var reader = perTurn.ExecuteReader();
            while (reader.Read())
            {
                turns++;

                var outcome = reader.IsDBNull(0) ? null : reader.GetString(0);
                switch (outcome)
                {
                    case "ok": ok++; break;
                    case "error": error++; break;
                    case "capHit": capHit++; break;
                    case "cancelled": cancelled++; break;
                    case "interrupted": cancelled++; break;
                    case "empty": empty++; break;
                    // Recorded before the field existed. Counted on its own rather than assumed to be a
                    // success — assuming would inflate the clean rate this whole view is judged on.
                    default: unrecorded++; break;
                }

                if (!reader.IsDBNull(1)) iterations.Add(reader.GetInt32(1));
                if (!reader.IsDBNull(2) && reader.GetInt64(2) != 0) thinking++;

                var hash = reader.IsDBNull(3) ? NoHash : reader.GetString(3);

                long? durationMs = null;
                if (!reader.IsDBNull(4) && !reader.IsDBNull(5)
                    && DateTimeOffset.TryParse(reader.GetString(4), out var started)
                    && DateTimeOffset.TryParse(reader.GetString(5), out var completed)
                    && completed >= started)
                {
                    durationMs = (long)(completed - started).TotalMilliseconds;
                    durations.Add(durationMs.Value);
                }

                if (!reader.IsDBNull(4) && DateTimeOffset.TryParse(reader.GetString(4), out var day))
                {
                    var key = day.UtcDateTime.ToString("yyyy-MM-dd");
                    byDay[key] = byDay.TryGetValue(key, out var n) ? n + 1 : 1;
                }

                if (!reader.IsDBNull(6) && !reader.IsDBNull(7))
                {
                    var window = reader.GetInt32(7);
                    if (window > 0)
                    {
                        contextPercents.Add(reader.GetInt32(6) * 100.0 / window);
                        windows.Add(window);
                    }
                }

                if (reader.IsDBNull(8) || reader.GetInt32(8) == 0) toolless++;

                // The verdict its owner left, if any. Rolled up whole-corpus AND into this turn's prompt
                // bucket, which is what makes "did that prompt edit help?" answerable from the same read.
                var judgement = verdicts.TryGetValue(reader.GetInt64(9), out var v)
                    ? (TurnFeedbackRating?)v.Rating
                    : null;
                if (judgement is not null)
                {
                    ratedTurns++;
                    if (judgement == TurnFeedbackRating.Down) negativeTurns++; else positiveTurns++;
                    if (judgement == TurnFeedbackRating.Down && !string.IsNullOrWhiteSpace(v.Note))
                    {
                        notes.Add(new FeedbackNote
                        {
                            ConversationId = v.ConversationId,
                            TurnId = reader.GetInt64(9),
                            Note = v.Note!,
                            Prompt = reader.IsDBNull(10) ? null : ConversationTitle.Shorten(reader.GetString(10)),
                            At = v.At,
                        });
                    }
                }

                if (!byPrompt.TryGetValue(hash, out var bucket))
                    bucket = (0, 0, new List<long>(), 0, 0);
                if (durationMs.HasValue) bucket.Durations.Add(durationMs.Value);
                byPrompt[hash] = (
                    bucket.Turns + 1,
                    bucket.Ok + (outcome == "ok" ? 1 : 0),
                    bucket.Durations,
                    bucket.Rated + (judgement is not null ? 1 : 0),
                    bucket.Negative + (judgement == TurnFeedbackRating.Down ? 1 : 0));
            }
        }

        // ── Tools, exploded out of each turn's trajectory array with json_each. One row per CALL, so a
        // turn that used the same tool twice contributes two — which is what "how often is it reached
        // for" means.
        var toolCalls = new Dictionary<string, (int Calls, List<long> Durations, int Failed)>(StringComparer.Ordinal);
        using (var tools = connection.CreateCommand())
        {
            tools.CommandText =
                """
                SELECT json_extract(t.value, '$.name.name'),
                       json_extract(t.value, '$.durationMs'),
                       json_extract(t.value, '$.summary'),
                       json_extract(t.value, '$.isError')
                FROM conversation_entries e, json_each(e.payload, '$.tools') t
                WHERE e.kind = $turn AND e.plugin = $plugin
                  AND (e.conversation_id = $surface OR e.conversation_id LIKE $pattern)
                UNION ALL
                -- The calls of turns that wrote them as steps, the results of turns that have ended.
                SELECT json_extract(r.payload, '$.call.name.name'),
                       json_extract(r.payload, '$.call.durationMs'),
                       json_extract(r.payload, '$.call.summary'),
                       json_extract(r.payload, '$.call.isError')
                FROM conversation_entries r
                WHERE r.kind = $result AND r.plugin = $plugin
                  AND (r.conversation_id = $surface OR r.conversation_id LIKE $pattern)
                  AND EXISTS (
                      SELECT 1 FROM conversation_entries e
                      WHERE e.plugin = r.plugin AND e.conversation_id = r.conversation_id
                        AND e.kind IN ('started', 'step', 'result', 'turn') AND e.kind = $turn
                        AND json_extract(e.payload, '$.turnKey') = json_extract(r.payload, '$.turnKey'));
                """;
            tools.Parameters.AddWithValue("$plugin", plugin);
            tools.Parameters.AddWithValue("$turn", KindTurn);
            tools.Parameters.AddWithValue("$result", KindResult);
            tools.Parameters.AddWithValue("$surface", surface);
            tools.Parameters.AddWithValue("$pattern", pattern);
            using var reader = tools.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var name = reader.GetString(0);
                if (!toolCalls.TryGetValue(name, out var bucket))
                    bucket = (0, new List<long>(), 0);
                // Every exploded row is a call. The duration list is separate because a refused call
                // never reached the dispatcher and carries none — counting only timed calls would drop
                // exactly the ones a review most wants to see.
                if (!reader.IsDBNull(1)) bucket.Durations.Add(reader.GetInt64(1));
                // A call failed when it was recorded as an error, or when its model-facing output leads
                // with "Error:" — the spelling a dispatcher that sets no flag still uses.
                var failed = (!reader.IsDBNull(3) && reader.GetInt64(3) == 1)
                    || (!reader.IsDBNull(2)
                        && reader.GetString(2).StartsWith("Error:", StringComparison.Ordinal));
                toolCalls[name] = (bucket.Calls + 1, bucket.Durations, bucket.Failed + (failed ? 1 : 0));
            }
        }

        var toolStats = toolCalls
            .Select(kv => new ToolStat
            {
                Name = kv.Key,
                Calls = kv.Value.Calls,
                MedianMs = Percentile(kv.Value.Durations, 50) ?? 0,
                MaxMs = kv.Value.Durations.Count > 0 ? kv.Value.Durations.Max() : 0,
                FailedCalls = kv.Value.Failed,
            })
            .OrderByDescending(t => t.Calls)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        return new ConversationStats
        {
            Conversations = conversations,
            DeletedConversations = deleted,
            Actors = actors,
            Turns = turns,
            OkTurns = ok,
            ErrorTurns = error,
            CapHitTurns = capHit,
            CancelledTurns = cancelled,
            EmptyTurns = empty,
            UnrecordedOutcomeTurns = unrecorded,
            MedianTurnMs = Percentile(durations, 50),
            P95TurnMs = Percentile(durations, 95),
            MaxTurnMs = durations.Count > 0 ? durations.Max() : null,
            MedianIterations = iterations.Count > 0 ? (int)Percentile(iterations.Select(i => (long)i).ToList(), 50)!.Value : null,
            MaxIterations = iterations.Count > 0 ? iterations.Max() : null,
            MedianContextPercent = PercentileOf(contextPercents, 50),
            MaxContextPercent = contextPercents.Count > 0 ? Math.Round(contextPercents.Max(), 1) : null,
            // One window across every reported turn, or nothing: two windows mean two denominators,
            // and a single number over them would describe neither.
            ContextWindow = windows.Count == 1 ? windows.Single() : null,
            ThinkingTurns = thinking,
            TurnsWithoutTool = toolless,
            ToolCalls = toolCalls.Sum(kv => kv.Value.Calls),
            Tools = toolStats,
            PromptVersions = byPrompt
                .Select(kv => new PromptVersionStat
                {
                    Hash = kv.Key == NoHash ? null : kv.Key,
                    Turns = kv.Value.Turns,
                    OkTurns = kv.Value.Ok,
                    MedianMs = Percentile(kv.Value.Durations, 50),
                    NegativeTurns = kv.Value.Negative,
                    RatedTurns = kv.Value.Rated,
                })
                .OrderByDescending(p => p.Turns)
                .ThenBy(p => p.Hash, StringComparer.Ordinal)
                .ToList(),
            Activity = byDay.Select(kv => new DailyTurnCount { Date = kv.Key, Turns = kv.Value }).ToList(),
            RatedTurns = ratedTurns,
            PositiveTurns = positiveTurns,
            NegativeTurns = negativeTurns,
            // No votes means no satisfaction rate — not a rate of zero, which would assert that every
            // answer failed. Same rule the durations above follow.
            SatisfactionPercent = ratedTurns > 0
                ? Math.Round(positiveTurns * 100.0 / ratedTurns, 1)
                : null,
            FeedbackNotes = notes.OrderByDescending(n => n.At).ToList(),
        };
    }

    /// <summary>Nearest-rank percentile over a list of measurements; null when nothing was measured.</summary>
    private static long? Percentile(List<long> values, int percentile)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    private static double? PercentileOf(List<double> values, int percentile)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count);
        return Math.Round(sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)], 1);
    }

    private IReadOnlyList<LlmMessage> GetModelContext(string plugin, string conversationId, bool attributeSpeakers) =>
        ModelContextProjection.Replay(
            GetReplay(plugin, conversationId), attributeSpeakers, id => ReadAttachment(plugin, id));

    // ---- attachments --------------------------------------------------------------------------

    public Task SaveAsync(
        string plugin, string owner, TurnAttachment attachment, byte[] bytes, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var held = _index?.Hold();
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO attachments (plugin, id, owner, conversation_id, kind, name, mime, size, created_at, bytes)
                    VALUES ($plugin, $id, $owner, NULL, $kind, $name, $mime, $size, $createdAt, $bytes);
                    """;
                cmd.Parameters.AddWithValue("$plugin", Required(plugin));
                cmd.Parameters.AddWithValue("$id", attachment.Id);
                cmd.Parameters.AddWithValue("$owner", owner);
                cmd.Parameters.AddWithValue("$kind", attachment.Kind);
                cmd.Parameters.AddWithValue("$name", attachment.Name);
                cmd.Parameters.AddWithValue("$mime", attachment.MimeType);
                cmd.Parameters.AddWithValue("$size", attachment.Size);
                cmd.Parameters.AddWithValue("$createdAt", _clock.GetUtcNow().ToString("O"));
                cmd.Parameters.AddWithValue("$bytes", bytes);
                cmd.ExecuteNonQuery();
            }
        });

    public Task<StoredAttachment?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ReadAttachment(Required(plugin), id));

    public Task<IReadOnlyList<StoredAttachment>?> ClaimAsync(
        string plugin, string owner, string conversationId, IReadOnlyList<string> ids,
        IReadOnlyCollection<string> inherited, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Required(plugin);
            lock (_writeGate)
            {
                var found = new List<StoredAttachment>(ids.Count);
                foreach (var id in ids)
                {
                    if (ReadAttachment(plugin, id) is not { } stored
                        || stored.Owner != owner
                        || (stored.ConversationId is { } tied && tied != conversationId && !inherited.Contains(tied)))
                        return (IReadOnlyList<StoredAttachment>?)null;
                    found.Add(stored);
                }

                using var held = _index?.Hold();
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                foreach (var stored in found.Where(a => a.ConversationId is null))
                {
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText =
                        "UPDATE attachments SET conversation_id = $cid WHERE plugin = $plugin AND id = $id AND conversation_id IS NULL;";
                    cmd.Parameters.AddWithValue("$cid", conversationId);
                    cmd.Parameters.AddWithValue("$plugin", plugin);
                    cmd.Parameters.AddWithValue("$id", stored.Attachment.Id);
                    cmd.ExecuteNonQuery();
                }

                transaction.Commit();
                return found.Select(a => a.ConversationId is null ? a with { ConversationId = conversationId } : a).ToList();
            }
        });

    public Task<int> RemoveUnusedAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var held = _index?.Hold();
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "DELETE FROM attachments WHERE conversation_id IS NULL AND created_at < $before;";
                cmd.Parameters.AddWithValue("$before", before.ToUniversalTime().ToString("O"));
                return cmd.ExecuteNonQuery();
            }
        });

    private StoredAttachment? ReadAttachment(string plugin, string id)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT owner, conversation_id, kind, name, mime, size
            FROM attachments WHERE plugin = $plugin AND id = $id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new StoredAttachment(
            new TurnAttachment
            {
                Id = id,
                Kind = reader.GetString(2),
                Name = reader.GetString(3),
                MimeType = reader.GetString(4),
                Size = reader.GetInt64(5),
            },
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            () => ReadAttachmentBytes(plugin, id));
    }

    // An attachment's bytes, read each time they are wanted. An attachment lasts as long as the turn
    // that names it, so one a reader holds is there; an empty file stands for one that is not.
    private byte[] ReadAttachmentBytes(string plugin, string id)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT bytes FROM attachments WHERE plugin = $plugin AND id = $id;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as byte[] ?? [];
    }

    private ConversationReplay GetReplay(string plugin, string conversationId)
    {
        // Only what the model will actually replay. The whole log is the corpus and grows without
        // bound — a room keyed to a channel is one conversation for the life of that channel — while
        // the replay is the latest checkpoint, the verbatim tail it keeps and the turns after it, so
        // only that is read.
        var taken = new List<ClearedMark>();
        var entries = LoadEntries(plugin, conversationId, fromLastCheckpoint: true, taken);

        string? summary = null;
        long checkpoint = 0;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Kind == ConversationEntryKind.Checkpoint)
            {
                summary = entries[i].CheckpointSummary;
                checkpoint = entries[i].Id;
                break;
            }
        }

        // A checkpoint carrying nothing is a RESET: the conversation continues from here with no
        // memory of what came before.
        var turns = new List<ConversationEntry>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind != ConversationEntryKind.Turn)
                continue;
            if (entries[i].Turn!.Outcome == TurnOutcome.Unfinished && IsRunnable(entries, i))
                continue;
            // A turn the joined turn took over is in the record and not in what the model reads.
            if (entries[i].SupersededBy is not null)
                continue;
            turns.Add(entries[i]);
        }

        return new ConversationReplay(string.IsNullOrWhiteSpace(summary) ? null : summary, turns)
        {
            Cleared = taken.Where(t => t.Id > checkpoint).Aggregate(ClearedContext.Nothing, (all, next) => all.With(next.What)),
        };
    }

    private bool SetTurnFeedback(
        string plugin, string conversationId, long turnId, TurnFeedbackRating? rating, string? note)
    {
        // Entry ids are sequential across the WHOLE log, so an id alone says nothing about who owns it.
        // Confirm this id is a turn of THIS conversation of THIS plugin before recording anything
        // against it: without that, a caller correctly scoped to its own conversation could still rate
        // a stranger's turn by naming a neighbouring id.
        // A branch holds the turns it inherits too, and a verdict on one is recorded under the conversation
        // that made it, so it reads the same from every branch that holds it.
        if (HomeOfTurn(plugin, conversationId, turnId, upTo: null) is not { } home)
            return false;

        // A cleared rating is stored as a record with a null rating rather than by removing the earlier
        // one — latest-wins resolution then reads it as "no verdict", and the log stays append-only.
        var payload = JsonSerializer.Serialize(
            new FeedbackPayload(turnId, rating, string.IsNullOrWhiteSpace(note) ? null : note.Trim()),
            StoreJsonContext.Default.FeedbackPayload);
        Insert(plugin, home, KindFeedback, _clock.GetUtcNow(), payload);
        return true;
    }

    private IReadOnlyList<ConversationRuleState> ListRuleChanges(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT created_at, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $rule
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$rule", KindRule);

        var changes = new List<ConversationRuleState>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.RulePayload) is { } rule)
                changes.Add(new ConversationRuleState(rule.Permission, rule.Title, rule.Allowed, DateTimeOffset.Parse(reader.GetString(0))));
        return changes;
    }

    private IReadOnlyList<ConversationRuleState> GetRules(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT created_at, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $rule
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$rule", KindRule);

        var standing = new Dictionary<string, ConversationRuleState>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.RulePayload) is not { } rule)
                continue;
            standing.Remove(rule.Permission);
            standing[rule.Permission] = new ConversationRuleState(
                rule.Permission, rule.Title, rule.Allowed, DateTimeOffset.Parse(reader.GetString(0)));
        }

        return [.. standing.Values];
    }

    private ConversationPreferences GetPreferences(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        // Newest first, and the fold below takes the first non-null it sees of each switch — so the scan stops as soon
        // as every switch is answered. Preference entries are a handful per
        // conversation (one per time somebody flipped a switch), so this is bounded by hand-typing.
        cmd.CommandText =
            """
            SELECT payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $preference
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$preference", KindPreference);

        bool? think = null;
        string? mode = null;
        string? model = null;
        using var reader = cmd.ExecuteReader();
        while ((think is null || mode is null || model is null) && reader.Read())
        {
            var set = JsonSerializer.Deserialize(reader.GetString(0), StoreJsonContext.Default.PreferencePayload);
            think ??= set?.Think;
            mode ??= set?.Mode;
            model ??= set?.Model;
        }

        return new ConversationPreferences(think, mode, model);
    }

    private void SetPreferences(string plugin, string conversationId, ConversationPreferences delta)
    {
        // An append saying nothing is still an append — and it would sit in the log claiming a switch was
        // touched when none was. Nothing to record is not an error, it is simply no entry.
        if (delta.Think is null && delta.Mode is null && delta.Model is null)
            return;

        Insert(plugin, conversationId, KindPreference, _clock.GetUtcNow(),
            JsonSerializer.Serialize(new PreferencePayload(delta.Think, delta.Mode, delta.Model), StoreJsonContext.Default.PreferencePayload));
    }

    private bool CreateConversation(string plugin, string conversationId)
    {
        lock (_writeGate)
        {
            using (var connection = Open())
            using (var exists = connection.CreateCommand())
            {
                // Idempotent by existence, not by kind: a conversation that already holds turns is a
                // conversation, and re-creating it would append a second birth to a log that already
                // says when it started. Under the write gate so two callers cannot both find it absent.
                exists.CommandText =
                    "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid LIMIT 1;";
                exists.Parameters.AddWithValue("$plugin", plugin);
                exists.Parameters.AddWithValue("$cid", conversationId);
                if (exists.ExecuteScalar() is not null)
                    return false;
            }

            using var held = _index?.Hold();
            using var connection2 = Open();
            using var cmd = connection2.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO conversation_entries (plugin, conversation_id, kind, created_at, payload)
                VALUES ($plugin, $cid, $kind, $createdAt, '{}');
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$cid", conversationId);
            cmd.Parameters.AddWithValue("$kind", KindCreated);
            cmd.Parameters.AddWithValue("$createdAt", _clock.GetUtcNow().ToString("O"));
            cmd.ExecuteNonQuery();
            return true;
        }
    }

    // ---- branches -----------------------------------------------------------------------------

    private BranchPayload? ReadBranch(string plugin, string conversationId)
    {
        using var connection = Open();
        return ReadBranch(connection, plugin, conversationId);
    }

    private static BranchPayload? ReadBranch(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT payload FROM conversation_entries "
            + "WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'branched' ORDER BY id LIMIT 1;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        return cmd.ExecuteScalar() is string payload
            ? JsonSerializer.Deserialize(payload, StoreJsonContext.Default.BranchPayload)
            : null;
    }

    // The highest turn a branch reads from its parent: its own cut, narrowed by the cut of whatever
    // reads the branch in turn. No cut keeps nothing.
    private static long CutOf(BranchPayload branch, long? upTo) =>
        upTo is { } outer ? Math.Min(branch.ThroughRecordId ?? 0, outer) : branch.ThroughRecordId ?? 0;

    // The conversation whose own entries hold the turn: the conversation itself, or the ancestor that
    // made it. Null when the conversation neither made nor inherits it.
    private string? HomeOfTurn(string plugin, string conversationId, long turnId, long? upTo)
    {
        if (upTo is { } cut && turnId > cut)
            return null;

        using var connection = Open();
        using (var own = connection.CreateCommand())
        {
            own.CommandText =
                "SELECT 1 FROM conversation_entries "
                + "WHERE id = $id AND plugin = $plugin AND conversation_id = $cid AND kind = $turn;";
            own.Parameters.AddWithValue("$id", turnId);
            own.Parameters.AddWithValue("$plugin", plugin);
            own.Parameters.AddWithValue("$cid", conversationId);
            own.Parameters.AddWithValue("$turn", KindTurn);
            if (own.ExecuteScalar() is not null)
                return conversationId;
        }

        return ReadBranch(connection, plugin, conversationId) is { } branch
            ? HomeOfTurn(plugin, branch.Parent, turnId, CutOf(branch, upTo))
            : null;
    }

    // The conversation whose own turns hold the call that made the change, looked for through a
    // branch's ancestors; null when the conversation is not a branch or no turn it reads holds the call.
    private string? HomeOfHandle(string plugin, string conversationId, string handle, long? upTo)
    {
        using var connection = Open();
        if (ReadBranch(connection, plugin, conversationId) is null)
            return null;

        var current = conversationId;
        while (true)
        {
            if (HoldsHandle(connection, plugin, current, handle, upTo))
                return current;
            if (ReadBranch(connection, plugin, current) is not { } branch)
                return null;

            upTo = CutOf(branch, upTo);
            current = branch.Parent;
        }
    }

    private string? FindChangeConversation(string plugin, string handle)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT e.conversation_id FROM conversation_entries e, json_each(e.payload, '$.tools') t
            WHERE e.plugin = $plugin AND e.kind = 'turn' AND json_extract(t.value, '$.pending.handle') = $handle
            UNION ALL
            SELECT r.conversation_id FROM conversation_entries r
            WHERE r.plugin = $plugin AND r.kind = 'result' AND json_extract(r.payload, '$.call.pending.handle') = $handle
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$handle", handle);
        return cmd.ExecuteScalar() as string;
    }

    private static bool HoldsHandle(SqliteConnection connection, string plugin, string conversationId, string handle, long? upTo)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT 1 FROM conversation_entries e, json_each(e.payload, '$.tools') t
            WHERE e.plugin = $plugin AND e.conversation_id = $cid AND e.kind = 'turn'
              AND ($upTo IS NULL OR e.id <= $upTo)
              AND json_extract(t.value, '$.pending.handle') = $handle
            UNION ALL
            SELECT 1 FROM conversation_entries r
            WHERE r.plugin = $plugin AND r.conversation_id = $cid AND r.kind = 'result'
              AND ($upTo IS NULL OR r.id <= $upTo)
              AND json_extract(r.payload, '$.call.pending.handle') = $handle
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$upTo", upTo is { } cut ? cut : DBNull.Value);
        cmd.Parameters.AddWithValue("$handle", handle);
        return cmd.ExecuteScalar() is not null;
    }

    private IReadOnlyList<string> ListAncestors(string plugin, string conversationId)
    {
        using var connection = Open();
        var ancestors = new List<string>();
        for (var next = ReadBranch(connection, plugin, conversationId); next is not null && !ancestors.Contains(next.Parent);)
        {
            ancestors.Add(next.Parent);
            next = ReadBranch(connection, plugin, next.Parent);
        }

        return ancestors;
    }

    private BranchOutcome CreateBranch(string plugin, string parentId, string branchId, long? throughRecordId)
    {
        lock (_writeGate)
        {
            using (var connection = Open())
            using (var exists = connection.CreateCommand())
            {
                exists.CommandText =
                    "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid LIMIT 1;";
                exists.Parameters.AddWithValue("$plugin", plugin);
                exists.Parameters.AddWithValue("$cid", parentId);
                if (exists.ExecuteScalar() is null)
                    return BranchOutcome.UnknownConversation;

                if (ReadBranch(connection, plugin, branchId) is { } standing)
                    return standing.Parent == parentId && standing.ThroughRecordId == throughRecordId
                        ? BranchOutcome.Exists
                        : BranchOutcome.Conflict;

                exists.Parameters["$cid"].Value = branchId;
                if (exists.ExecuteScalar() is not null)
                    return BranchOutcome.Conflict;
            }

            if (throughRecordId is { } through && HomeOfTurn(plugin, parentId, through, upTo: null) is null)
                return BranchOutcome.NotATurn;

            Insert(plugin, branchId, KindBranched, _clock.GetUtcNow(),
                JsonSerializer.Serialize(new BranchPayload(parentId, throughRecordId), StoreJsonContext.Default.BranchPayload));
            return BranchOutcome.Created;
        }
    }

    private BranchSource? OriginOf(string plugin, string conversationId)
    {
        using var connection = Open();
        return ReadBranch(connection, plugin, conversationId) is { } branch
            ? new BranchSource(
                branch.Parent, branch.ThroughRecordId,
                TitleOf(connection, plugin, branch.Parent), IsGone(connection, plugin, branch.Parent))
            : null;
    }

    private IReadOnlyList<BranchListing> ListBranches(string plugin, string parentId)
    {
        using var connection = Open();
        var children = new List<(string Id, BranchPayload Payload)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT conversation_id, payload FROM conversation_entries
                WHERE kind = 'branched' AND plugin = $plugin AND json_extract(payload, '$.parent') = $parent
                ORDER BY id;
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$parent", parentId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.BranchPayload) is { } payload)
                    children.Add((reader.GetString(0), payload));
        }

        var listed = new List<BranchListing>();
        foreach (var (id, payload) in children)
            if (OwnFirstPrompt(connection, plugin, id) is { } prompt && !IsGone(connection, plugin, id))
                listed.Add(new BranchListing(
                    id, ConversationTitle.For(NameOf(connection, plugin, id) ?? (prompt.Length == 0 ? null : prompt)), payload.ThroughRecordId));
        return listed;
    }

    // The conversation's first prompt with words in it among its own turns; the empty string when it holds
    // turns but none of them has words; null when it holds no turn of its own.
    private static string? OwnFirstPrompt(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
            SELECT json_extract(payload, '$.userPrompt') FROM conversation_entries c
            WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ('turn', 'started') AND {NotRewoundSql("c")}
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        using var reader = cmd.ExecuteReader();
        var any = false;
        while (reader.Read())
        {
            any = true;
            if (!reader.IsDBNull(0) && !string.IsNullOrWhiteSpace(reader.GetString(0)))
                return reader.GetString(0);
        }

        return any ? string.Empty : null;
    }

    // A conversation's title: the name the person gave it, else its own first prompt, or the one it inherits when it holds none of its own.
    private static string TitleOf(SqliteConnection connection, string plugin, string conversationId)
    {
        for (var next = conversationId; next is not null;)
        {
            if (NameOf(connection, plugin, next) is { } name)
                return name;
            if (OwnFirstPrompt(connection, plugin, next) is { Length: > 0 } prompt)
                return ConversationTitle.For(prompt);
            next = ReadBranch(connection, plugin, next)?.Parent;
        }

        return ConversationTitle.NewConversation;
    }

    // The name the person gave the conversation; null when they gave none, or took it back.
    private static string? NameOf(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT json_extract(payload, '$.title') FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $named ORDER BY id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$named", KindNamed);
        return cmd.ExecuteScalar() is string { Length: > 0 } name ? name : null;
    }

    // Whether the conversation is soft-deleted, or holds nothing at all.
    private static bool IsGone(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
            SELECT COUNT(*) = 0 OR
                   MAX(CASE WHEN kind = 'deleted' THEN id ELSE 0 END)
                       > MAX(CASE WHEN kind <> 'deleted' AND {NotBookkeepingSql} THEN id ELSE 0 END)
            FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$feedback", KindFeedback);
        cmd.Parameters.AddWithValue("$preference", KindPreference);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    private long Insert(
        string plugin, string conversationId, string kind, DateTimeOffset createdAt, string payload,
        long? replayFrom = null)
    {
        lock (_writeGate)
        {
            using var held = _index?.Hold();
            using var connection = Open();
            return InsertRow(connection, plugin, conversationId, kind, createdAt, payload, replayFrom);
        }
    }

    // Writes one entry, in the connection's transaction when it has one, and answers its id. The caller holds the write gate.
    private static long InsertRow(
        SqliteConnection connection, string plugin, string conversationId, string kind, DateTimeOffset createdAt, string payload, long? replayFrom)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO conversation_entries (plugin, conversation_id, kind, created_at, payload, replay_from)
            VALUES ($plugin, $cid, $kind, $createdAt, $payload, $replayFrom);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$replayFrom", replayFrom is { } from ? from : DBNull.Value);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$createdAt", createdAt.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$payload", payload);
        // Read back under the same lock as the insert — last_insert_rowid() is per-connection, and
        // the connection is the caller's own, so it can only ever name the row just written.
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>
    /// The conversation's entries, oldest first. <paramref name="fromLastCheckpoint"/> narrows the read
    /// to the latest checkpoint and everything after it — the model's replay window — instead of the
    /// whole log.
    /// </summary>
    /// <remarks>
    /// The checkpoint itself is included, because its summary is the first thing replayed. A
    /// conversation with no checkpoint reads whole either way, which is the same answer.
    /// <para>
    /// A narrowed read is for the projection ONLY. Anything describing the conversation to a person —
    /// a transcript, a listing, a verdict — has to see every entry, and a tombstone or a preference
    /// resolved from a truncated log would answer from the newest fragment as though nothing preceded it.
    /// </para>
    /// </remarks>
    private List<ConversationEntry> LoadEntries(
        string plugin, string conversationId, bool fromLastCheckpoint = false, List<ClearedMark>? cleared = null)
    {
        // A conversation with neither a branch's cut nor a rewind reads from its own log, narrowed in SQL when asked.
        if (ReadBranch(plugin, conversationId) is null && !HasRewinds(plugin, conversationId))
            return LoadOwnEntries(plugin, conversationId, fromLastCheckpoint, upTo: null, rewindsUpTo: null, cleared);

        // The replay window of a branch can begin in the conversation it was made from (a checkpoint of its own may
        // keep an inherited tail), and a rewind can take back the latest checkpoint, so the window is cut from the whole
        // chain.
        var chain = LoadChain(plugin, conversationId, upTo: null, rewindsUpTo: null, cleared);
        if (!fromLastCheckpoint)
            return chain;

        var last = chain.FindLastIndex(e => e.Kind == ConversationEntryKind.Checkpoint);
        if (last < 0)
            return chain;

        var from = chain[last].ReplayFromId ?? chain[last].Id;
        return chain.Where(e => e.Id >= from).ToList();
    }

    // A branch's history: the entries of the conversation it was made from through the cut (through that
    // conversation's own cut when it is a branch too, and through the earliest cut of its own rewinds, which can name an
    // inherited turn), each marked with the conversation that holds it, and then the branch's own. Nothing is copied; every
    // entry is read from where it is stored. Of the rewinds, only those written no later than <paramref name="rewindsUpTo"/>
    // apply (a branch is not changed by a rewind of the conversation it was made from after it was made); null applies all.
    // <paramref name="cleared"/> is given what the requests of the conversation were sent without, the parent's first.
    private List<ConversationEntry> LoadChain(
        string plugin, string conversationId, long? upTo, long? rewindsUpTo, List<ClearedMark>? cleared = null)
    {
        var ownCleared = cleared is null ? null : new List<ClearedMark>();
        var own = LoadOwnEntries(plugin, conversationId, fromLastCheckpoint: false, upTo, rewindsUpTo, ownCleared);
        if (ReadBranch(plugin, conversationId) is not { } branch)
        {
            cleared?.AddRange(ownCleared!);
            return own;
        }

        long? madeAt;
        List<RewindMark> rewinds;
        using (var connection = Open())
        {
            madeAt = BranchEntryId(connection, plugin, conversationId);
            rewinds = ReadRewinds(connection, plugin, conversationId, rewindsUpTo);
        }

        // A rewind names a turn the branch inherits when it names one before the branch was made: the parent is read through it.
        var cut = CutOf(branch, upTo);
        foreach (var rewind in rewinds)
            cut = Math.Min(cut, rewind.Through);
        var parentRewinds = rewindsUpTo is { } outer ? Math.Min(madeAt ?? outer, outer) : madeAt;
        List<ConversationEntry> entries =
        [
            .. LoadChain(plugin, branch.Parent, cut, parentRewinds, cleared)
                .Select(e => e with { HomeConversationId = e.HomeConversationId ?? branch.Parent }),
            .. own,
        ];
        cleared?.AddRange(ownCleared!);
        return entries;
    }

    // The entries stored under one conversation id. Turns and checkpoints past <paramref name="upTo"/> are
    // left out; a verdict or a decision is read wherever it was recorded, because it belongs to its record.
    private List<ConversationEntry> LoadOwnEntries(
        string plugin, string conversationId, bool fromLastCheckpoint, long? upTo, long? rewindsUpTo, List<ClearedMark>? cleared = null)
    {
        using var connection = Open();
        // Rewinds hide a stretch of the log, so a narrowed read, which starts at a checkpoint, is never made of a conversation that has one.
        var rewinds = ReadRewinds(connection, plugin, conversationId, rewindsUpTo);
        using var cmd = connection.CreateCommand();
        // The read starts at the latest checkpoint, or at the oldest turn it keeps when it keeps a tail.
        cmd.CommandText = fromLastCheckpoint
            ? "SELECT id, kind, created_at, payload, replay_from FROM conversation_entries "
              + "WHERE plugin = $plugin AND conversation_id = $cid AND id >= COALESCE("
              + "(SELECT COALESCE(replay_from, id) FROM conversation_entries "
              + "WHERE plugin = $plugin AND conversation_id = $cid AND kind = $checkpoint "
              + "ORDER BY id DESC LIMIT 1), 0) "
              + "ORDER BY id ASC;"
            : "SELECT id, kind, created_at, payload, replay_from FROM conversation_entries "
              + "WHERE plugin = $plugin AND conversation_id = $cid ORDER BY id ASC;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        if (fromLastCheckpoint)
            cmd.Parameters.AddWithValue("$checkpoint", KindCheckpoint);

        var entries = new List<ConversationEntry>();
        // Verdicts are appended after the turn they judge, so they are collected on the way past and
        // attached below. Latest-wins falls out of the id ordering: a later verdict simply overwrites
        // the earlier one in the map, and a cleared one leaves a null behind.
        var feedback = new Dictionary<long, TurnFeedback?>();
        // How each change ended, by handle, latest-wins for the same reason.
        var settled = new Dictionary<string, ConfirmationResolution>(StringComparer.Ordinal);
        // The steps of the turns that wrote them, by turn key, as they pass; and the keys of the turns that ended.
        var passed = new Dictionary<string, List<(string Kind, string Payload)>>(StringComparer.Ordinal);
        var ended = new HashSet<string>(StringComparer.Ordinal);
        // The turns taken over by a joined turn, by the message id they were started with.
        var superseded = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var kind = reader.GetString(1);
            var createdAt = DateTimeOffset.Parse(reader.GetString(2));
            var payload = reader.GetString(3);

            if (upTo is { } cut && id > cut && kind is KindTurn or KindCheckpoint or KindStarted or KindStep or KindResult or KindCleared)
                continue;
            if (rewinds.Count > 0 && (kind is KindTurn or KindCheckpoint or KindStarted or KindStep or KindResult or KindCleared) && IsRewound(rewinds, id))
                continue;

            if (kind == KindDeleted || kind == KindBranched || kind == KindMoved || kind == KindRewound)
            {
                // A soft-delete tombstone is bookkeeping, not content — never surfaced in the transcript
                // (and its payload is empty, so it must not reach the turn deserializer below).
                continue;
            }
            if (kind == KindFeedback)
            {
                var recorded = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.FeedbackPayload);
                if (recorded is not null)
                {
                    feedback[recorded.TurnId] = recorded.Rating is null
                        ? null
                        : new TurnFeedback(recorded.Rating.Value, recorded.Note, createdAt);
                }
                continue;
            }
            if (kind == KindCleared)
            {
                if (cleared is not null && JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ClearedContext) is { } without)
                    cleared.Add(new ClearedMark(id, without));
                continue;
            }
            if (kind == KindSuperseded)
            {
                if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.SupersededPayload) is { } taken)
                    superseded[taken.MessageId] = taken.By;
                continue;
            }
            if (kind == KindConfirmation)
            {
                var resolved = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ConfirmationPayload);
                if (resolved is not null)
                    settled[resolved.Handle] = new ConfirmationResolution(resolved.Status, resolved.Result, createdAt);
                continue;
            }
            if (kind is KindPreference or KindCreated or KindRule or KindNamed or "schedule" or "schedule-removed" or "schedule-run"
                or KindSubagent or KindSubagentReport or KindReview)
            {
                // Neither is a thing that was said. They carry their own payload shapes, so they must
                // not reach the turn deserializer in the else-branch below, which would
                // fail on one and leave the conversation unreadable.
                continue;
            }
            if (kind == KindStep || kind == KindResult)
            {
                // Read with the turn they belong to, below.
                if (TurnKeyOf(payload) is { } stepKey)
                {
                    if (!passed.TryGetValue(stepKey, out var held))
                        passed[stepKey] = held = [];
                    held.Add((kind, payload));
                }

                continue;
            }
            if (kind == KindCheckpoint)
            {
                long? replayFrom = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                entries.Add(ConversationEntry.ForCheckpoint(payload, createdAt, replayFrom) with { Id = id });
            }
            else
            {
                var turn = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ConversationTurnRecord);
                if (turn is null)
                    continue;

                // A head stands for its turn until the turn's end is read; the end replaces it.
                if (kind == KindTurn && turn.TurnKey is { } endedKey)
                    ended.Add(endedKey);
                entries.Add(ConversationEntry.ForTurn(turn) with { Id = id });
            }
        }

        entries.RemoveAll(e => e.Turn is { Outcome: TurnOutcome.Unfinished, TurnKey: { } key } && ended.Contains(key));
        HydrateSteps(plugin, conversationId, entries, fromLastCheckpoint ? null : passed);
        if (rewinds.Count > 0)
            entries = MarkEdited(plugin, conversationId, entries, rewinds);

        if (superseded.Count > 0)
        {
            for (var i = 0; i < entries.Count; i++)
                if (entries[i].Turn?.MessageId is { } startedWith && superseded.TryGetValue(startedWith, out var by))
                    entries[i] = entries[i] with { SupersededBy = by };
        }

        if (feedback.Count == 0 && settled.Count == 0)
            return entries;

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind != ConversationEntryKind.Turn)
                continue;

            if (feedback.TryGetValue(entries[i].Id, out var verdict) && verdict is not null)
                entries[i] = entries[i] with { Feedback = verdict };

            if (settled.Count > 0 && entries[i].Turn!.Tools.Any(t => t.Pending is not null))
                entries[i] = entries[i] with { Turn = entries[i].Turn! with { Tools = SettledTools(entries[i].Turn!.Tools, settled) } };
        }

        return entries;
    }

    // ---- steps --------------------------------------------------------------------------------

    private static string? TurnKeyOf(string payload) =>
        JsonSerializer.Deserialize(payload, StoreJsonContext.Default.KeyedPayload)?.TurnKey;

    // Puts back, on the turns that wrote steps, what the steps recorded: an end whose tools are empty reads the
    // results of its key, and a turn with no end reads as unfinished, with the calls and results it has.
    // <paramref name="passed"/> holds the steps a full read went past; a narrowed read asks for them by key.
    private void HydrateSteps(
        string plugin, string conversationId, List<ConversationEntry> entries,
        Dictionary<string, List<(string Kind, string Payload)>>? passed)
    {
        var needed = new List<string>();
        foreach (var entry in entries)
            if (entry.Turn is { TurnKey: { } key } turn && (turn.Outcome == TurnOutcome.Unfinished || turn.Tools.Count == 0))
                needed.Add(key);
        if (needed.Count == 0)
            return;

        var logs = passed ?? GatherSteps(plugin, conversationId, needed);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Turn is not { TurnKey: { } key } turn || !(turn.Outcome == TurnOutcome.Unfinished || turn.Tools.Count == 0))
                continue;

            var assembled = Assemble(turn, logs.GetValueOrDefault(key));
            var record = assembled.Record;
            // A turn a later turn follows is read as it stands: a call without a
            // result is cut off in what is read, and nothing is written into the turn.
            if (turn.Outcome == TurnOutcome.Unfinished && !IsRunnable(entries, i))
                record = record with { Tools = Answered(assembled.Steps, assembled.Results) };
            entries[i] = entries[i] with
            {
                Turn = record,
                CreatedAt = turn.Outcome == TurnOutcome.Unfinished ? record.CompletedAt : entries[i].CreatedAt,
            };
        }
    }

    // The calls of a turn's rounds, each with the result recorded for it, or with the cut-off answer when none was: the
    // results as the model reads them.
    private List<RecordedToolCall> Answered(List<TurnStep> steps, List<TurnResult> results) =>
        [.. Rounds(steps, results).Where(round => round.Steer is null).SelectMany((round, index) => round.Calls.Select(call =>
            round.Results.FirstOrDefault(r => r.CallId == call.Id)
            ?? new RecordedToolCall(call.Name, call.Arguments, _cutCallNote, 0, IsError: true, CallId: call.Id, Round: index)))];

    // Whether a turn of the entries has a turn after it, of another key.
    private static bool HasLaterTurn(IReadOnlyList<ConversationEntry> entries, int index)
    {
        var key = entries[index].Turn!.TurnKey;
        for (var j = index + 1; j < entries.Count; j++)
            if (entries[j].Kind == ConversationEntryKind.Turn && entries[j].Turn!.TurnKey != key)
                return true;
        return false;
    }

    // An unfinished turn with no turn after it is the one a turn runs on or resumes: its steps are not replayed, and a
    // turn that starts ends it. Every other unfinished turn is read as it stands.
    private static bool IsRunnable(IReadOnlyList<ConversationEntry> entries, int index) =>
        !HasLaterTurn(entries, index);

    private static (ConversationTurnRecord Record, List<TurnStep> Steps, List<TurnResult> Results) Assemble(
        ConversationTurnRecord record, IReadOnlyList<(string Kind, string Payload)>? log)
    {
        var steps = new List<TurnStep>();
        var results = new List<TurnResult>();
        foreach (var (kind, payload) in log ?? [])
        {
            if (kind == KindStep)
            {
                if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.TurnStep) is { } step)
                    steps.Add(step);
            }
            else if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.TurnResult) is { } result)
            {
                results.Add(result);
            }
        }

        var unfinished = record.Outcome == TurnOutcome.Unfinished;
        var last = steps.Select(s => s.At).Concat(results.Select(r => r.At)).DefaultIfEmpty(record.StartedAt).Max();
        var thinking = string.Concat(steps.Select(s => s.Thinking)) + record.Thinking;
        var steered = steps.Where(s => s.Steer is not null).Select(s => s.Steer!).ToList();
        // Each call is placed in the response that made it, for a result written without its round.
        var rounds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (step, index) in steps.Where(s => s.Steer is null).Select((s, i) => (s, i)))
            foreach (var call in step.Calls)
                if (call.Id is { } id)
                    rounds.TryAdd(id, index);
        return (
            record with
            {
                Tools = record.Tools.Count > 0 ? record.Tools : [.. results.Select(r =>
                    r.Call.Round is null && r.Call.CallId is { } id && rounds.TryGetValue(id, out var round)
                        ? r.Call with { Round = round }
                        : r.Call)],
                Thinking = record.Tools.Count > 0 ? record.Thinking : thinking.Length == 0 ? null : thinking,
                Steers = record.Steers ?? (steered.Count > 0 ? steered : null),
                Iterations = unfinished ? steps.Count(s => s.Steer is null) : record.Iterations,
                CompletedAt = unfinished ? last : record.CompletedAt,
            },
            steps, results);
    }

    // The steps and results of the given turn keys of one conversation, in the order they were written.
    private Dictionary<string, List<(string Kind, string Payload)>> GatherSteps(
        string plugin, string conversationId, IReadOnlyList<string> keys)
    {
        var gathered = new Dictionary<string, List<(string Kind, string Payload)>>(StringComparer.Ordinal);
        using var connection = Open();
        foreach (var chunk in keys.Distinct(StringComparer.Ordinal).Chunk(400))
        {
            using var cmd = connection.CreateCommand();
            var names = chunk.Select((_, i) => $"$k{i}").ToList();
            cmd.CommandText =
                "SELECT kind, payload, json_extract(payload, '$.turnKey') FROM conversation_entries "
                // The kind comes first: a checkpoint's payload is text, and its key is never read.
                + "WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ($step, $result) "
                + "AND json_extract(payload, '$.turnKey') IN (" + string.Join(", ", names) + ") ORDER BY id ASC;";
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$cid", conversationId);
            cmd.Parameters.AddWithValue("$step", KindStep);
            cmd.Parameters.AddWithValue("$result", KindResult);
            for (var i = 0; i < chunk.Length; i++)
                cmd.Parameters.AddWithValue(names[i], chunk[i]);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(2);
                if (!gathered.TryGetValue(key, out var held))
                    gathered[key] = held = [];
                held.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        return gathered;
    }

    private UnfinishedTurn? GetUnfinished(string plugin, string conversationId)
    {
        var open = ReadUnfinished(plugin, conversationId);
        if (open.Count == 0)
            return null;

        var (id, head) = open[^1];
        var key = head.TurnKey!;
        var log = GatherSteps(plugin, conversationId, [key]).GetValueOrDefault(key);
        var (record, steps, results) = Assemble(head, log);
        var rounds = Rounds(steps, results);
        var attachments = new List<StoredAttachment>();
        foreach (var reference in head.Attachments ?? [])
            if (ReadAttachment(plugin, reference.Id) is { } stored)
                attachments.Add(stored.AsRecorded(reference));

        var entry = ConversationEntry.ForTurn(record) with { Id = id };
        return new UnfinishedTurn(key, entry, rounds, attachments);
    }

    // The results of each step: those whose call id the step's calls name, in the order they were written.
    private static List<TurnRound> Rounds(List<TurnStep> steps, List<TurnResult> results)
    {
        var rounds = new List<TurnRound>(steps.Count);
        var taken = new HashSet<int>();
        foreach (var step in steps)
        {
            if (step.Steer is { } steer)
            {
                rounds.Add(new TurnRound([], [], step.Thinking, steer));
                continue;
            }

            var ids = step.Calls.Select(c => c.Id).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
            var mine = new List<RecordedToolCall>();
            for (var i = 0; i < results.Count; i++)
                if (!taken.Contains(i) && results[i].Call.CallId is { } callId && ids.Contains(callId))
                {
                    taken.Add(i);
                    mine.Add(results[i].Call);
                }

            rounds.Add(new TurnRound(step.Calls, mine, step.Thinking));
        }

        return rounds;
    }

    // Every conversation whose newest turn head has no end, read conversation by conversation as GetUnfinished reads one.
    private IReadOnlyList<UnfinishedConversation> ListUnfinished(string plugin)
    {
        var candidates = new List<string>();
        using (var connection = Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT DISTINCT h.conversation_id FROM conversation_entries h
                WHERE h.plugin = $plugin AND h.kind = $started AND json_extract(h.payload, '$.turnKey') IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM conversation_entries t
                      WHERE t.plugin = h.plugin AND t.conversation_id = h.conversation_id AND t.kind = $turn
                        AND json_extract(t.payload, '$.turnKey') = json_extract(h.payload, '$.turnKey'));
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$started", KindStarted);
            cmd.Parameters.AddWithValue("$turn", KindTurn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                candidates.Add(reader.GetString(0));
        }

        var found = new List<UnfinishedConversation>();
        foreach (var conversationId in candidates)
        {
            if (IsHidden(plugin, conversationId) || ReadUnfinished(plugin, conversationId) is not [.., (_, var head)])
                continue;
            found.Add(new UnfinishedConversation(conversationId, head.TurnKey!, head.MessageId, head.UserDisplay, head.StartedAt));
        }

        return found;
    }

    // Whether the conversation's newest marker hides it: a deleted entry no turn has followed.
    private bool IsHidden(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT kind FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ($deleted, $started, $turn)
            ORDER BY id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$deleted", KindDeleted);
        cmd.Parameters.AddWithValue("$started", KindStarted);
        cmd.Parameters.AddWithValue("$turn", KindTurn);
        return cmd.ExecuteScalar() as string == KindDeleted;
    }

    // The conversation's own turns with a head and no end, oldest first.
    private List<(long Id, ConversationTurnRecord Head)> ReadUnfinished(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT h.id, h.payload FROM conversation_entries h
            WHERE h.plugin = $plugin AND h.conversation_id = $cid AND h.kind IN ('started', 'step', 'result', 'turn')
              AND h.kind = $started AND json_extract(h.payload, '$.turnKey') IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM conversation_entries t
                  WHERE t.plugin = h.plugin AND t.conversation_id = h.conversation_id
                    AND t.kind IN ('started', 'step', 'result', 'turn') AND t.kind = $turn
                    AND json_extract(t.payload, '$.turnKey') = json_extract(h.payload, '$.turnKey'))
              AND NOT EXISTS (
                  SELECT 1 FROM conversation_entries l
                  WHERE l.plugin = h.plugin AND l.conversation_id = h.conversation_id
                    AND l.id > h.id AND l.kind IN ($started, $turn)
                    AND json_extract(l.payload, '$.turnKey') IS NOT json_extract(h.payload, '$.turnKey'))
            ORDER BY h.id ASC;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$started", KindStarted);
        cmd.Parameters.AddWithValue("$turn", KindTurn);
        var open = new List<(long, ConversationTurnRecord)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.ConversationTurnRecord) is { TurnKey: not null } head)
                open.Add((reader.GetInt64(0), head));
        return open;
    }

    // The conversation's last turn, when a continuation may pick it up: an interrupted turn. Null when the last turn is any other, or there is none.
    private ConversationEntry? Continuation(string plugin, string conversationId)
    {
        var entries = LoadEntries(plugin, conversationId, fromLastCheckpoint: false);
        var last = entries.Count - 1;
        while (last >= 0 && entries[last].Kind != ConversationEntryKind.Turn)
            last--;
        if (last < 0)
            return null;

        var turn = entries[last].Turn!;
        return turn.Outcome == TurnOutcome.Interrupted
            ? entries[last]
            : null;
    }

    private int InterruptUnfinished(string plugin, string conversationId, string? exceptKey)
    {
        var count = 0;
        foreach (var (_, head) in ReadUnfinished(plugin, conversationId))
        {
            if (head.TurnKey == exceptKey)
                continue;

            var key = head.TurnKey!;
            var (_, steps, results) = Assemble(head, GatherSteps(plugin, conversationId, [key]).GetValueOrDefault(key));

            // A call the turn made and never saw answered replays as one that was cut off, not as one never made.
            foreach (var (round, index) in Rounds(steps, results).Where(r => r.Steer is null).Select((r, i) => (r, i)))
                foreach (var call in round.Calls.Where(c => round.Results.All(r => r.CallId != c.Id)))
                    Insert(plugin, conversationId, KindResult, _clock.GetUtcNow(), JsonSerializer.Serialize(
                        new TurnResult(key, conversationId, _clock.GetUtcNow(),
                            new RecordedToolCall(call.Name, call.Arguments, _cutCallNote, 0, IsError: true, CallId: call.Id, Round: index)),
                        StoreJsonContext.Default.TurnResult));

            // The end names the steps by key and holds none of them, so the results are stored once.
            var now = _clock.GetUtcNow();
            InsertTurn(plugin, conversationId, now, JsonSerializer.Serialize(
                head with { Outcome = TurnOutcome.Interrupted, CompletedAt = now, Iterations = steps.Count(s => s.Steer is null), Tools = [] },
                StoreJsonContext.Default.ConversationTurnRecord));
            count++;
        }

        return count;
    }

    // Every turn of the plugin completed in [from, until), oldest first, each with the verdict that
    // stands for it. A turn's conversation is the ConversationId its record carries.
    private IReadOnlyList<ConversationEntry> ListTurns(string plugin, DateTimeOffset? from, DateTimeOffset? until)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT id, kind, created_at, payload FROM conversation_entries "
            + "WHERE plugin = $plugin AND kind IN ($turn, $feedback) ORDER BY id ASC;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$turn", KindTurn);
        cmd.Parameters.AddWithValue("$feedback", KindFeedback);

        var turns = new List<ConversationEntry>();
        var feedback = new Dictionary<long, TurnFeedback?>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var createdAt = DateTimeOffset.Parse(reader.GetString(2));
            var payload = reader.GetString(3);
            if (reader.GetString(1) == KindFeedback)
            {
                if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.FeedbackPayload) is { } recorded)
                    feedback[recorded.TurnId] = recorded.Rating is null ? null : new TurnFeedback(recorded.Rating.Value, recorded.Note, createdAt);
                continue;
            }

            if ((from is { } start && createdAt < start) || (until is { } end && createdAt >= end))
                continue;
            if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ConversationTurnRecord) is { } turn)
                turns.Add(ConversationEntry.ForTurn(turn) with { Id = id, CreatedAt = createdAt });
        }

        var stepped = Enumerable.Range(0, turns.Count)
            .Where(i => turns[i].Turn is { TurnKey: not null, Tools.Count: 0 })
            .GroupBy(i => turns[i].Turn!.ConversationId, StringComparer.Ordinal);
        foreach (var conversation in stepped)
        {
            var logs = GatherSteps(plugin, conversation.Key, [.. conversation.Select(i => turns[i].Turn!.TurnKey!)]);
            foreach (var i in conversation)
                turns[i] = turns[i] with { Turn = Assemble(turns[i].Turn!, logs.GetValueOrDefault(turns[i].Turn!.TurnKey!)).Record };
        }

        for (var i = 0; i < turns.Count; i++)
            if (feedback.TryGetValue(turns[i].Id, out var verdict) && verdict is not null)
                turns[i] = turns[i] with { Feedback = verdict };
        return turns;
    }

    // The recorded calls with each change's ending attached to the call that made it.
    private static List<RecordedToolCall> SettledTools(
        IReadOnlyList<RecordedToolCall> tools, Dictionary<string, ConfirmationResolution> settled) =>
        [
            .. tools.Select(t => t.Pending is { } pending && settled.TryGetValue(pending.Handle, out var resolution)
                ? t with { Pending = pending with { Resolution = resolution } }
                : t),
        ];

    private SqliteConnection Open() => ConversationDatabase.Open(_connectionString);
}
