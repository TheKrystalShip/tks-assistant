using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// The appends an index of what was said follows, and what such an index reads of the log in the same transaction. The reads are
// static and take the caller's connection, whose transaction every command on it joins.
public sealed partial class SqliteConversationStore
{
    private readonly ITurnIndex? _index;

    // Appends an entry together with what it changes in the index; with no index, the entry alone.
    private long InsertIndexed(
        string plugin, string conversationId, string kind, DateTimeOffset createdAt, string payload,
        Action<ITurnIndex, SqliteConnection, SqliteTransaction, long> follow)
    {
        if (_index is null)
            return Insert(plugin, conversationId, kind, createdAt, payload);

        lock (_writeGate)
        {
            using var connection = Open();
            using (_index.Hold())
            {
                _index.Prepare(connection);
                using var transaction = connection.BeginTransaction(deferred: false);
                var id = InsertRow(connection, plugin, conversationId, kind, createdAt, payload, replayFrom: null);
                follow(_index, connection, transaction, id);
                transaction.Commit();
                return id;
            }
        }
    }

    private long InsertTurn(string plugin, string conversationId, DateTimeOffset createdAt, string payload) =>
        InsertIndexed(plugin, conversationId, KindTurn, createdAt, payload,
            (index, connection, transaction, id) => index.Recorded(connection, transaction, plugin, conversationId, id));

    /// <summary>
    /// Up to <paramref name="most"/> of the turns the conversation itself holds and shows that ended and stand after the entry
    /// <paramref name="after"/>, oldest first: not those it inherits, nor those a rewind took back.
    /// </summary>
    public static IReadOnlyList<LoggedTurn> TurnsAfter(SqliteConnection connection, string plugin, string conversationId, long after, int most) =>
        Logged(connection, plugin, $"plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND id > $id AND {NotRewoundSql("conversation_entries")}",
            [("$cid", conversationId), ("$id", after)], $"ORDER BY id LIMIT {most}");

    /// <summary>
    /// Up to <paramref name="most"/> of the turns that ended before <paramref name="turn"/> in its conversation, the nearest first; where the
    /// conversation is a branch, those it inherits follow its own.
    /// </summary>
    public static IReadOnlyList<LoggedTurn> TurnsBefore(SqliteConnection connection, string plugin, LoggedTurn turn, int most)
    {
        var before = new List<LoggedTurn>();
        var (conversation, last) = (turn.Turn.ConversationId, turn.Id);
        while (true)
        {
            before.AddRange(Logged(connection, plugin,
                $"plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND id < $id AND {NotRewoundSql("conversation_entries")}",
                [("$cid", conversation), ("$id", last)], $"ORDER BY id DESC LIMIT {most - before.Count}").AsEnumerable().Reverse());
            if (before.Count >= most || ReadBranch(connection, plugin, conversation) is not { ThroughRecordId: { } through } branch)
                return before;
            (conversation, last) = (branch.Parent, through + 1);
        }
    }

    /// <summary>The entry of the turn that stands in place <paramref name="place"/> (from 1) of those the conversation itself holds and shows; null when it has fewer.</summary>
    public static long? TurnInPlace(SqliteConnection connection, string plugin, string conversationId, int place)
    {
        using var cmd = Reading(connection, plugin,
            $"SELECT id FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND {NotRewoundSql("conversation_entries")} ORDER BY id LIMIT 1 OFFSET $skip;",
            [("$cid", conversationId), ("$skip", place - 1)]);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>The first turn the conversation itself holds and shows in which the person wrote something; null when none has ended.</summary>
    public static LoggedTurn? FirstAsked(SqliteConnection connection, string plugin, string conversationId) =>
        Logged(connection, plugin,
            $"""
             id = (SELECT id FROM conversation_entries
                   WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND {NotRewoundSql("conversation_entries")}
                     AND json_extract(payload, '$.source') IS NULL AND trim(COALESCE(json_extract(payload, '$.userPrompt'), '')) <> ''
                   ORDER BY id LIMIT 1)
             """,
            [("$cid", conversationId)]).SingleOrDefault();

    /// <summary>
    /// The turns whose own entry, or the results of whose calls, hold one of <paramref name="texts"/> as they are stored, in the
    /// conversations whose key begins with <paramref name="prefix"/>; shown or not. The caller reads each to see what holds it.
    /// </summary>
    public static IReadOnlyList<LoggedTurn> TurnsHolding(
        SqliteConnection connection, string plugin, string prefix, IReadOnlyCollection<string> texts)
    {
        var found = new Dictionary<long, LoggedTurn>();
        foreach (var chunk in texts.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Chunk(100))
        {
            var holds = string.Join(" OR ", chunk.Select((_, i) => $"instr(e.payload, $t{i}) > 0"));
            foreach (var turn in Logged(connection, plugin,
                $"""
                 plugin = $plugin AND kind IN ('turn', 'started') AND id IN (
                     SELECT e.id FROM conversation_entries e
                     WHERE e.plugin = $plugin AND e.conversation_id >= $prefix AND e.conversation_id < $past
                       AND e.kind IN ('turn', 'started') AND ({holds})
                     UNION
                     SELECT o.id FROM conversation_entries e JOIN conversation_entries o
                       ON o.plugin = e.plugin AND o.conversation_id = e.conversation_id AND o.kind IN ('started', 'step', 'result', 'turn')
                      AND o.kind IN ('turn', 'started') AND json_extract(o.payload, '$.turnKey') = json_extract(e.payload, '$.turnKey')
                     WHERE e.plugin = $plugin AND e.conversation_id >= $prefix AND e.conversation_id < $past
                       AND e.kind = 'result' AND ({holds}))
                 """,
                [("$prefix", prefix), ("$past", PastPrefix(prefix)), .. chunk.Select((text, i) => ($"$t{i}", (object)text))]))
                found[turn.Id] = turn;
        }

        return [.. found.Values.OrderBy(t => t.Id)];
    }

    /// <summary>The turn of the conversation a memory line came from, by what the line's source names; null when the log holds none.</summary>
    public static LoggedTurn? TurnOf(SqliteConnection connection, string plugin, string conversationId, MemorySource source)
    {
        if (source.RecordId is { } recorded)
            return Logged(connection, plugin, "plugin = $plugin AND id = $id AND kind = 'turn'", [("$id", recorded)]).SingleOrDefault();

        // A line saved while its turn ran names the message the turn was begun with, or when it began.
        return source.MessageId is { } message
            ? Logged(connection, plugin, "plugin = $plugin AND conversation_id = $cid AND kind IN ('turn', 'started') AND instr(payload, $message) > 0",
                    [("$cid", conversationId), ("$message", JsonEncodedText.Encode(message).ToString())])
                .LastOrDefault(t => t.Turn.MessageId == message || t.Turn.Steers?.Any(s => s.MessageId == message) == true)
            : Logged(connection, plugin, "plugin = $plugin AND conversation_id = $cid AND kind IN ('turn', 'started') AND created_at >= $at",
                    [("$cid", conversationId), ("$at", source.At.ToUniversalTime().ToString("O"))], "ORDER BY id LIMIT 4")
                .LastOrDefault(t => t.Turn.StartedAt == source.At);
    }

    /// <summary>
    /// Where the memory reviews of the conversations whose key begins with <paramref name="prefix"/> say they saw the entry
    /// <paramref name="key"/>, each with the conversation the review was of, and the line where it saved one; empty where it took it out.
    /// </summary>
    public static IReadOnlyList<(MemoryOrigin Origin, string Line)> ReviewedSources(SqliteConnection connection, string plugin, string prefix, string key)
    {
        using var cmd = Reading(connection, plugin,
            """
            SELECT conversation_id, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id >= $prefix AND conversation_id < $past AND kind = 'review' AND instr(payload, $key) > 0;
            """,
            [("$prefix", prefix), ("$past", PastPrefix(prefix)), ("$key", key)]);
        var origins = new List<(MemoryOrigin, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.MemoryReviewPayload) is not { } review)
                continue;
            var conversation = reader.GetString(0);
            origins.AddRange(review.Remembered.Select(line => (line, line.Text)).Concat(review.Forgotten.Select(line => (line, "")))
                .Where(l => l.line.Key == key && l.line.Source is not null)
                .Select(l => (new MemoryOrigin(conversation, l.line.Source), l.Item2)));
        }

        return origins;
    }

    /// <summary>
    /// The memory reviews of the conversations whose key begins with <paramref name="prefix"/> that took a line out, each with the
    /// conversation it was of.
    /// </summary>
    public static IReadOnlyList<(string ConversationId, MemoryReviewRecord Review)> ReviewsThatTookOut(
        SqliteConnection connection, string plugin, string prefix)
    {
        using var cmd = Reading(connection, plugin,
            """
            SELECT conversation_id, created_at, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id >= $prefix AND conversation_id < $past AND kind = 'review' AND json_array_length(payload, '$.forgotten') > 0
            ORDER BY id;
            """,
            [("$prefix", prefix), ("$past", PastPrefix(prefix))]);
        var reviews = new List<(string, MemoryReviewRecord)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(2), StoreJsonContext.Default.MemoryReviewPayload) is { } stored)
                reviews.Add((reader.GetString(0),
                    new MemoryReviewRecord(DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture), stored.Remembered, stored.Forgotten)));
        return reviews;
    }

    /// <summary>
    /// Rewrites what the model was shown in the conversations whose key begins with <paramref name="prefix"/>, where it holds one of
    /// <paramref name="texts"/>: the reminder beside a message, and the calls of a turn, each as its function answers that it is to
    /// stand. A result cut to make room holds a part of its text apart from its turn: it leaves with what is rewritten. Answers how
    /// many entries changed.
    /// </summary>
    public static int RewriteShown(
        SqliteConnection connection, string plugin, string prefix, IReadOnlyCollection<string> texts, Func<string, string> reminders,
        Func<RecordedToolCall, RecordedToolCall> calls)
    {
        var found = new List<(long Id, string Kind, string Payload)>();
        var seen = new HashSet<long>();
        foreach (var chunk in texts.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Chunk(100))
        {
            using var select = Reading(connection, plugin,
                $"""
                 SELECT id, kind, payload FROM conversation_entries
                 WHERE plugin = $plugin AND conversation_id >= $prefix AND conversation_id < $past AND kind IN ('turn', 'started', 'result')
                   AND ({string.Join(" OR ", chunk.Select((_, i) => $"instr(payload, $t{i}) > 0"))});
                 """,
                [("$prefix", prefix), ("$past", PastPrefix(prefix)), .. chunk.Select((text, i) => ($"$t{i}", (object)text))]);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                if (seen.Add(reader.GetInt64(0)))
                    found.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }

        var gone = new HashSet<(string CallId, int Characters)>();
        var changed = found.Count(entry => Rewrite(connection, entry.Id, entry.Kind, entry.Payload, reminders, calls, gone));
        ForgetCleared(connection, plugin, prefix, gone);
        return changed;
    }

    /// <summary>Rewrites what the model was shown in one turn, as <see cref="RewriteShown"/> does.</summary>
    public static void RewriteTurn(SqliteConnection connection, long id, Func<string, string> reminders, Func<RecordedToolCall, RecordedToolCall> calls)
    {
        using var read = Reading(connection, null,
            "SELECT kind, payload, plugin, conversation_id FROM conversation_entries WHERE id = $id AND kind IN ('turn', 'started');", [("$id", id)]);
        string kind, payload, plugin, conversation;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read())
                return;
            (kind, payload, plugin, conversation) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
        }

        var gone = new HashSet<(string CallId, int Characters)>();
        Rewrite(connection, id, kind, payload, reminders, calls, gone);
        ForgetCleared(connection, plugin, conversation, gone);
    }

    // `gone` takes the results that no longer stand as they were read, by their call and their first length.
    private static bool Rewrite(
        SqliteConnection connection, long id, string kind, string payload, Func<string, string> reminders, Func<RecordedToolCall, RecordedToolCall> calls,
        HashSet<(string CallId, int Characters)> gone)
    {
        RecordedToolCall Written(RecordedToolCall call)
        {
            var with = calls(call);
            if (with != call && call.CallId is { } callId)
                gone.Add((callId, (call.Read ?? call.Summary).Length));
            return with;
        }

        string? written = null;
        if (kind == KindResult)
        {
            if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.TurnResult) is { } result && Written(result.Call) is var call && call != result.Call)
                written = JsonSerializer.Serialize(result with { Call = call }, StoreJsonContext.Default.TurnResult);
        }
        else if (JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ConversationTurnRecord) is { } turn)
        {
            var tools = turn.Tools.Select(Written).ToList();
            var reminder = turn.Reminder is { } beside ? reminders(beside) : null;
            if (reminder != turn.Reminder || !tools.SequenceEqual(turn.Tools))
                written = JsonSerializer.Serialize(turn with { Tools = tools, Reminder = reminder }, StoreJsonContext.Default.ConversationTurnRecord);
        }

        if (written is null)
            return false;
        using var update = Reading(connection, null, "UPDATE conversation_entries SET payload = $payload WHERE id = $id;", [("$payload", written), ("$id", id)]);
        return update.ExecuteNonQuery() > 0;
    }

    /// <summary>The turns of the given entries that the log still holds.</summary>
    public static IReadOnlyList<LoggedTurn> TurnsNamed(SqliteConnection connection, string plugin, IReadOnlyCollection<long> ids)
    {
        var turns = new List<LoggedTurn>();
        foreach (var chunk in ids.Distinct().Chunk(400))
            turns.AddRange(Logged(connection, plugin,
                $"plugin = $plugin AND kind = 'turn' AND id IN ({string.Join(", ", chunk.Select((_, i) => $"$i{i}"))})",
                [.. chunk.Select((id, i) => ($"$i{i}", (object)id))]));
        return turns;
    }

    /// <summary>The entry a turn's start was written under; null for a turn that wrote none.</summary>
    public static long? StartOf(SqliteConnection connection, string plugin, ConversationTurnRecord turn)
    {
        if (turn.TurnKey is not { } key)
            return null;
        using var cmd = Reading(connection, plugin,
            "SELECT id FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ('started', 'step', 'result', 'turn') "
            + "AND kind = 'started' AND json_extract(payload, '$.turnKey') = $key ORDER BY id LIMIT 1;",
            [("$cid", turn.ConversationId), ("$key", key)]);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>Whether a longer message took the place of the one the turn answers, so that what it said stands there.</summary>
    public static bool IsSuperseded(SqliteConnection connection, string plugin, ConversationTurnRecord turn)
    {
        if (turn.MessageId is not { Length: > 0 } message)
            return false;
        using var cmd = Reading(connection, plugin,
            "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'superseded' AND json_extract(payload, '$.messageId') = $message LIMIT 1;",
            [("$cid", turn.ConversationId), ("$message", message)]);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>The turns of the shorter messages that the one <paramref name="turn"/> answers took the place of.</summary>
    public static IReadOnlyList<LoggedTurn> TurnsReplacedBy(SqliteConnection connection, string plugin, ConversationTurnRecord turn)
    {
        if (turn.MessageId is not { Length: > 0 } message)
            return [];
        var taken = new List<string>();
        using (var cmd = Reading(connection, plugin,
            "SELECT json_extract(payload, '$.messageId') FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'superseded' AND json_extract(payload, '$.by') = $message;",
            [("$cid", turn.ConversationId), ("$message", message)]))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                taken.Add(reader.GetString(0));
        return [.. taken.SelectMany(id => TurnsAnswering(connection, plugin, turn.ConversationId, id))];
    }

    /// <summary>The turns that answer the message, in the conversation that holds them.</summary>
    public static IReadOnlyList<LoggedTurn> TurnsAnswering(SqliteConnection connection, string plugin, string conversationId, string messageId) =>
        [.. Logged(connection, plugin, "plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND instr(payload, $message) > 0",
            [("$cid", conversationId), ("$message", JsonEncodedText.Encode(messageId).ToString())]).Where(t => t.Turn.MessageId == messageId)];

    /// <summary>The entries of the turns that ended after the entry <paramref name="after"/> in the conversation, whether it shows them or not.</summary>
    public static IReadOnlyList<long> EndedAfter(SqliteConnection connection, string plugin, string conversationId, long after)
    {
        using var cmd = Reading(connection, plugin,
            "SELECT id FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = 'turn' AND id > $id;",
            [("$cid", conversationId), ("$id", after)]);
        var ids = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Whether the conversation is deleted, or holds nothing.</summary>
    public static bool IsDeleted(SqliteConnection connection, string plugin, string conversationId) => IsGone(connection, plugin, conversationId);

    /// <summary>Whether the conversation is a sub-agent's of another.</summary>
    public static bool IsSubagentOf(SqliteConnection connection, string plugin, string conversationId)
    {
        using var cmd = Reading(connection, plugin,
            "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND kind = 'subagent' AND json_extract(payload, '$.childKey') = $cid LIMIT 1;",
            [("$cid", conversationId)]);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>What the conversation is called: what the person's list shows it under.</summary>
    public static string TitleIn(SqliteConnection connection, string plugin, string conversationId) => TitleOf(connection, plugin, conversationId);

    /// <summary>Whether a rewind took the turn back from the conversation that holds it.</summary>
    public static bool IsTakenBack(SqliteConnection connection, string plugin, string conversationId, long id) =>
        IsRewound(ReadRewinds(connection, plugin, conversationId, upTo: null), id);

    /// <summary>
    /// The conversations, with the plugin of each and how many turns it holds, that hold a turn that ended, are not deleted and are no sub-agent's, the one
    /// something was last said in first.
    /// </summary>
    public static IReadOnlyList<(string Plugin, string ConversationId, int Turns)> ConversationsWithTurns(SqliteConnection connection, string? plugin, string? prefix)
    {
        using var cmd = Reading(connection, null,
            $"""
             SELECT plugin, conversation_id, SUM(kind = 'turn') FROM conversation_entries
             WHERE ($only IS NULL OR plugin = $only) AND ($prefix IS NULL OR conversation_id >= $prefix AND conversation_id < $past)
               AND (plugin, conversation_id) NOT IN (
                   SELECT plugin, json_extract(payload, '$.childKey') FROM conversation_entries WHERE kind = 'subagent')
             GROUP BY plugin, conversation_id
             HAVING SUM(kind = 'turn') > 0
                AND MAX(CASE WHEN kind = 'deleted' THEN id ELSE 0 END) <= MAX(CASE WHEN kind <> 'deleted' AND {NotBookkeepingSql} THEN id ELSE 0 END)
             ORDER BY MAX(id) DESC;
             """,
            [("$only", (object?)plugin ?? DBNull.Value), ("$prefix", (object?)prefix ?? DBNull.Value), ("$past", prefix is null ? DBNull.Value : PastPrefix(prefix)), ("$feedback", KindFeedback), ("$preference", KindPreference)]);
        var found = new List<(string, string, int)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            found.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        return found;
    }

    // The first key after every key that begins with the prefix, which ends in the sign that parts it from the rest.
    private static string PastPrefix(string prefix) => prefix[..^1] + (char)(prefix[^1] + 1);

    // The turns a predicate over the log keeps, each once, its end before its start, with what its steps recorded, oldest first.
    private static List<LoggedTurn> Logged(
        SqliteConnection connection, string plugin, string where, IReadOnlyList<(string Name, object Value)> values, string order = "ORDER BY id")
    {
        var turns = new List<LoggedTurn>();
        using (var cmd = Reading(connection, plugin, $"SELECT id, kind, payload FROM conversation_entries WHERE {where} {order};", values))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                if (JsonSerializer.Deserialize(reader.GetString(2), StoreJsonContext.Default.ConversationTurnRecord) is { } turn)
                    turns.Add(new LoggedTurn(reader.GetInt64(0), reader.GetString(1) == KindTurn, turn));
        }

        turns.Sort((a, b) => a.Id.CompareTo(b.Id));

        // A start is the turn's only while no end of its key stands in its conversation.
        turns.RemoveAll(t => !t.Ended && t.Turn.TurnKey is { } key && HasEnded(connection, plugin, t.Turn.ConversationId, key));
        for (var i = 0; i < turns.Count; i++)
        {
            if (turns[i].Turn is not { TurnKey: { } key, Tools.Count: 0 } stepped)
                continue;
            var log = new List<(string Kind, string Payload)>();
            using var steps = Reading(connection, plugin,
                // The kinds come first: a checkpoint's payload is text, and its key is never read.
                "SELECT kind, payload FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ('started', 'step', 'result', 'turn') "
                + "AND json_extract(payload, '$.turnKey') = $key AND kind IN ('step', 'result') ORDER BY id;",
                [("$cid", stepped.ConversationId), ("$key", key)]);
            using var reader = steps.ExecuteReader();
            while (reader.Read())
                log.Add((reader.GetString(0), reader.GetString(1)));
            turns[i] = turns[i] with { Turn = Assemble(stepped, log).Record };
        }

        return turns;
    }

    private static bool HasEnded(SqliteConnection connection, string plugin, string conversationId, string key)
    {
        using var cmd = Reading(connection, plugin,
            "SELECT 1 FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind IN ('started', 'step', 'result', 'turn') "
            + "AND json_extract(payload, '$.turnKey') = $key AND kind = 'turn' LIMIT 1;",
            [("$cid", conversationId), ("$key", key)]);
        return cmd.ExecuteScalar() is not null;
    }

    private static SqliteCommand Reading(
        SqliteConnection connection, string? plugin, string sql, IReadOnlyList<(string Name, object Value)> values)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        if (plugin is not null)
            cmd.Parameters.AddWithValue("$plugin", plugin);
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
