using System.Text.Json;

using Microsoft.Data.Sqlite;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// A conversation's rewinds: one `rewound` entry, carried as { throughRecordId }, hides every turn, checkpoint and step of the
// conversation whose id lies after the cut and before the entry. The entries stay in the store; only reads skip them.
public sealed partial class SqliteConversationStore
{
    // A rewind of a conversation: the id of its entry and the cut it names.
    private readonly record struct RewindMark(long Id, long Through);

    // The `rewound` entries are the one thing a rewind adds to the log; the SQL that skips what one hides, for a query over
    // conversation_entries aliased <alias>: true when no rewind of the entry's conversation hides it.
    private static string NotRewoundSql(string alias) =>
        $"""
        NOT EXISTS (
            SELECT 1 FROM conversation_entries w
            WHERE w.plugin = {alias}.plugin AND w.conversation_id = {alias}.conversation_id AND w.kind = 'rewound'
              AND w.id > {alias}.id AND json_extract(w.payload, '$.throughRecordId') < {alias}.id)
        """;

    public Task<bool> CanRewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ShowsTurn(Required(plugin), conversationId, throughRecordId));

    public Task<RewindOutcome> RewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Rewind(Required(plugin), conversationId, throughRecordId));

    public Task<RewindState?> GetRewindAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ReadRewindState(Required(plugin), conversationId));

    // The rewinds of a conversation, oldest first, those written no later than <paramref name="upTo"/> when it is given.
    private static List<RewindMark> ReadRewinds(SqliteConnection connection, string plugin, string conversationId, long? upTo)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT id, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'rewound' AND ($upTo IS NULL OR id <= $upTo)
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$upTo", upTo is { } cut ? cut : DBNull.Value);
        var marks = new List<RewindMark>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.RewoundPayload) is { } payload)
                marks.Add(new RewindMark(reader.GetInt64(0), payload.ThroughRecordId));
        return marks;
    }

    private bool HasRewinds(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'rewound' LIMIT 1;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        return cmd.ExecuteScalar() is not null;
    }

    // Whether a rewind hides the entry id: its cut is before it and the rewind was written after it.
    private static bool IsRewound(List<RewindMark> rewinds, long id)
    {
        foreach (var rewind in rewinds)
            if (rewind.Through < id && id < rewind.Id)
                return true;
        return false;
    }

    // The id of a branch's first entry: the rewinds of the conversation it was made from that came after it do not reach it.
    private static long? BranchEntryId(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT id FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'branched' ORDER BY id LIMIT 1;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    // Whether the conversation shows the turn: what a history of it holds under that record id.
    private bool ShowsTurn(string plugin, string conversationId, long throughRecordId) =>
        throughRecordId == 0
        || (throughRecordId > 0
            && LoadEntries(plugin, conversationId).Any(e =>
                e.Kind == ConversationEntryKind.Turn && e.Id == throughRecordId && e.Turn!.Outcome != TurnOutcome.Unfinished));

    private RewindOutcome Rewind(string plugin, string conversationId, long throughRecordId)
    {
        lock (_writeGate)
        {
            if (!ShowsTurn(plugin, conversationId, throughRecordId))
                return RewindOutcome.NotATurn;

            InsertIndexed(plugin, conversationId, KindRewound, _clock.GetUtcNow(),
                JsonSerializer.Serialize(new RewoundPayload(throughRecordId), StoreJsonContext.Default.RewoundPayload),
                (index, connection, transaction, _) => index.Rewound(connection, transaction, plugin, conversationId, throughRecordId));
            return RewindOutcome.Rewound;
        }
    }

    // Every turn of the conversation's chain after the cut and before the rewind, whatever earlier rewinds hid, oldest first.
    private List<ConversationEntry> TurnsBetween(string plugin, string conversationId, RewindMark rewind) =>
        [.. LoadChain(plugin, conversationId, upTo: null, rewindsUpTo: 0)
            .Where(e => e.Kind == ConversationEntryKind.Turn && e.Id > rewind.Through && e.Id < rewind.Id)];

    private RewindState? ReadRewindState(string plugin, string conversationId)
    {
        RewindMark latest;
        bool opening;
        using (var connection = Open())
        {
            var rewinds = ReadRewinds(connection, plugin, conversationId, upTo: null);
            if (rewinds.Count == 0)
                return null;

            latest = rewinds[^1];
            using var after = connection.CreateCommand();
            after.CommandText =
                """
                SELECT 1 FROM conversation_entries
                WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ('turn', 'started') AND id > $rewind LIMIT 1;
                """;
            after.Parameters.AddWithValue("$plugin", plugin);
            after.Parameters.AddWithValue("$cid", conversationId);
            after.Parameters.AddWithValue("$rewind", latest.Id);
            opening = after.ExecuteScalar() is null;
        }

        var cut = latest.Through == 0
            ? null
            : LoadChain(plugin, conversationId, upTo: null, rewindsUpTo: 0)
                .FirstOrDefault(e => e.Kind == ConversationEntryKind.Turn && e.Id == latest.Through)?.Turn?.CompletedAt;
        var turns = TurnsBetween(plugin, conversationId, latest).Select(e => e.Turn!).ToList();
        return new RewindState(latest.Through, cut, turns, opening);
    }

    // Marks, among the conversation's own entries, the first turn after each rewind that took turns back and does not send
    // the first of them again unchanged.
    private List<ConversationEntry> MarkEdited(string plugin, string conversationId, List<ConversationEntry> own, List<RewindMark> rewinds)
    {
        List<ConversationEntry>? everything = null;
        foreach (var rewind in rewinds)
        {
            var first = own.FindIndex(e => e.Kind == ConversationEntryKind.Turn && e.Id > rewind.Id);
            if (first < 0 || own[first].Edited)
                continue;

            everything ??= LoadChain(plugin, conversationId, upTo: null, rewindsUpTo: 0);
            // The message the new turn replaces is the first turn after the cut the rewind hid; the turn is an edit of it when
            // its words or its files differ, and a retry when it sends them unchanged.
            var replaced = everything.FirstOrDefault(e => e.Kind == ConversationEntryKind.Turn && e.Id > rewind.Through && e.Id < rewind.Id)?.Turn;
            var sent = own[first].Turn!;
            if (replaced is not null
                && (replaced.UserPrompt != sent.UserPrompt
                    || !(replaced.Attachments ?? []).Select(a => a.Id).SequenceEqual((sent.Attachments ?? []).Select(a => a.Id))))
                own[first] = own[first] with { Edited = true };
        }

        return own;
    }
}
