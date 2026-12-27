using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

// The switch, the reading of what is stored, and the words that are owed to leave: everything that takes more than one short piece.
internal sealed partial class PastIndex
{
    // What a piece holds the database for, and the fewest and the most turns it does whatever they take.
    private static readonly TimeSpan PieceTime = TimeSpan.FromMilliseconds(100);
    private const int LeastTurns = 4, MostTurns = 100;

    // Whether words that left may still stand in the write-ahead log.
    private volatile bool _logHolds;

    // What is owed and could not be brought to what may be found, since when: it is passed over for a while.
    private readonly ConcurrentDictionary<(string Plugin, string Subject, long Id), DateTimeOffset> _unsettled = [];

    /// <summary>Raised in a transaction that leaves words owed; <see cref="SettlePiece"/> takes them once it is through.</summary>
    public event Action? Owes;

    // ---- the switch -------------------------------------------------------------------------------

    /// <summary>Whether the person's past conversations with the agent are searched.</summary>
    public bool IsOn(string plugin, string subject)
    {
        if (!Enabled)
            return false;
        using var connection = Open();
        return Searched(connection, plugin, subject);
    }

    /// <summary>The tools a turn of the person's is offered: all of <paramref name="tools"/>, or without the search's for one who switched it off.</summary>
    public IReadOnlyList<LlmToolDefinition> Of(string plugin, string subject, IReadOnlyList<LlmToolDefinition> tools) =>
        !Enabled || IsOn(plugin, subject) ? tools : [.. tools.Where(t => t.Name != BaseTools.SearchConversations)];

    /// <summary>Switches the search of the person's past conversations with the agent. Off empties it; on has everything stored read again.</summary>
    public void Set(string plugin, string subject, bool on) => InTransaction((connection, transaction) =>
    {
        if (on)
        {
            Run(connection, "DELETE FROM past_off WHERE plugin = $plugin AND subject = $subject", ("$plugin", plugin), ("$subject", subject));
            return;
        }

        Run(connection, "INSERT OR IGNORE INTO past_off (plugin, subject) VALUES ($plugin, $subject)", ("$plugin", plugin), ("$subject", subject));
        Empty(connection, transaction, plugin, subject);
    }, erases: true);

    /// <summary>How the search of the person's past conversations with the agent stands.</summary>
    public PastConversations StateOf(string plugin, string subject)
    {
        using var connection = Open();
        if (!Enabled || !Searched(connection, plugin, subject))
            return new PastConversations();

        var prefix = ConversationKeys.PrefixOf(subject);
        var (held, since) = (0, (DateTimeOffset?)null);
        using (var read = Command(connection,
            "SELECT COUNT(since), MIN(since) FROM past_read WHERE plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix",
            ("$plugin", plugin), ("$prefix", prefix)))
        using (var reader = read.ExecuteReader())
            if (reader.Read())
                (held, since) = (reader.GetInt32(0), reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture));

        var stored = SqliteConversationStore.ConversationsWithTurns(connection, plugin, prefix);
        var waiting = stored.Count(c => ReadThrough(connection, plugin, c.ConversationId) != long.MaxValue);
        return new PastConversations
        {
            On = true,
            Conversations = held,
            Since = since,
            Reading = waiting == 0 ? null : new PastReading { Read = stored.Count - waiting, Of = stored.Count },
        };
    }

    /// <summary>Whether conversations of the person's with the agent are still to be read, so that a search may miss what they hold.</summary>
    public bool IsReading(string plugin, string subject) => Waiting(plugin, subject).Count > 0;

    // ---- the reading ------------------------------------------------------------------------------

    /// <summary>
    /// The conversations whose stored turns are not all read, with how many each holds that are not, the one something was last said in first;
    /// of one person under one agent, or of everyone.
    /// </summary>
    public IReadOnlyList<(string Plugin, string ConversationId, int Turns)> Waiting(string? plugin = null, string? subject = null)
    {
        if (!Enabled)
            return [];
        using var connection = Open();
        var off = new HashSet<(string, string)>();
        using (var switches = Command(connection, "SELECT plugin, subject FROM past_off"))
        using (var reader = switches.ExecuteReader())
            while (reader.Read())
                off.Add((reader.GetString(0), reader.GetString(1)));

        var waiting = new List<(string, string, int)>();
        foreach (var stored in SqliteConversationStore.ConversationsWithTurns(connection, plugin, subject is null ? null : ConversationKeys.PrefixOf(subject)))
            if (ConversationKeys.Split(stored.ConversationId) is { } named && !off.Contains((stored.Plugin, named.Subject))
                && ReadThrough(connection, stored.Plugin, stored.ConversationId) is var through && through != long.MaxValue)
                waiting.Add(through == 0 ? stored
                    : (stored.Plugin, stored.ConversationId, SqliteConversationStore.EndedAfter(connection, stored.Plugin, stored.ConversationId, through).Count));
        return waiting;
    }

    /// <summary>
    /// Reads the next piece of a stored conversation into the search, in one transaction, unless it has been read, was deleted or is not
    /// searched by now. Answers how many turns it put in, how many it went through, and whether more are left.
    /// </summary>
    public (int Put, int Seen, bool More) ReadPiece(string plugin, string conversationId)
    {
        var piece = (0, 0, false);
        InTransaction((connection, transaction) =>
        {
            if (ConversationKeys.Split(conversationId) is not null && ViewOf(connection, plugin, conversationId) is { Searched: true } view && view.Through != long.MaxValue)
                piece = ReadOn(connection, transaction, view);
        }, erases: false);
        return piece;
    }

    // Puts the next turns the conversation shows, and that may be found, into the search, from where its reading stands.
    private (int Put, int Seen, bool More) ReadOn(SqliteConnection connection, SqliteTransaction transaction, View view)
    {
        KeepOutForgotten(connection, view.Plugin, view.Subject);
        var taken = SqliteMemoryStore.TakenOut(connection, view.Subject, view.Plugin);
        var turns = SqliteConversationStore.TurnsAfter(connection, view.Plugin, view.Key, view.Through, MostTurns);
        var clock = Stopwatch.StartNew();
        var (put, seen, through) = (0, 0, view.Through);
        DateTimeOffset? since = null;
        foreach (var turn in turns)
        {
            if (seen >= LeastTurns && clock.Elapsed >= PieceTime)
                break;
            (seen, through) = (seen + 1, turn.Id);
            if (StaysOut(connection, view.Plugin, turn, taken))
            {
                KeepOutWhole(connection, view.Plugin, turn);
                KeepOutSayers(connection, view, turn, taken);
                // It gave the title of the turns after it.
                view = ViewOf(connection, view.Plugin, view.Key);
            }

            // The index may hold it from before the conversation counted as unread.
            if (!MayEnter(connection, view, turn))
            {
                _engine.ForgetItem(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(view.Subject, view.Plugin), KeyOf(turn.Id));
                continue;
            }

            Write(connection, transaction, view, turn);
            since ??= turn.Turn.StartedAt;
            put++;
        }

        var more = seen < turns.Count || turns.Count == MostTurns;
        MarkRead(connection, view.Plugin, view.Key, since, more ? through : null);
        return (put, seen, more);
    }

    // What the person had forgotten or made private before their conversations were searched: its text is gone with where it came from, and
    // the memory reviews still name the turns they saw it in. The turns that saved it or were shown it say so as they are read.
    private static void KeepOutForgotten(SqliteConnection connection, string plugin, string subject)
    {
        var scope = ConversationKeys.ScopeOf(subject);
        if (ReadThrough(connection, plugin, scope) == long.MaxValue)
            return;
        var prefix = ConversationKeys.PrefixOf(subject);
        foreach (var entry in SqliteMemoryStore.TakenOut(connection, subject, plugin))
            foreach (var (origin, line) in SqliteConversationStore.ReviewedSources(connection, plugin, prefix, entry.Key))
                if (TurnFrom(connection, plugin, prefix, origin) is { } turn)
                    foreach (var saying in SayersOf(connection, plugin, prefix, turn, origin.Source?.Kind, line).Turns.Prepend(turn))
                        KeepOut(connection, plugin, saying.Turn.ConversationId, saying.Id);
        MarkRead(connection, plugin, scope, null, null);
    }

    // A turn that saved an entry that has been taken out since is not alone: the turns that said it leave with it, read by now or not.
    private void KeepOutSayers(SqliteConnection connection, View view, LoggedTurn turn, IReadOnlyList<MemoryTaken> taken)
    {
        foreach (var line in TurnFacts.LinesSaved(turn.Turn).Where(line => taken.Any(t => t.Key == line.Key)))
            if (SayersOf(connection, view.Plugin, ConversationKeys.PrefixOf(view.Subject), turn, MemorySource.Message, line.Text).Turns is { Count: > 0 } saying)
            {
                Leave(connection, view.Plugin, view.Subject, saying);
                Owes?.Invoke();
            }
    }

    // ---- what is owed -----------------------------------------------------------------------------

    // Has the engine's item of each turn brought to what may be found of it.
    private static void Owe(SqliteConnection connection, string plugin, string subject, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return;
        using var owe = Command(connection, "INSERT OR IGNORE INTO past_owed (plugin, subject, record_id) VALUES ($plugin, $subject, $id)", ("$plugin", plugin), ("$subject", subject));
        var id = owe.Parameters.Add("$id", SqliteType.Integer);
        foreach (var owed in ids)
        {
            id.Value = owed;
            owe.ExecuteNonQuery();
        }
    }

    // One piece of what is owed to the person, in the act's own transaction; what is left follows it.
    private void Settle(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject)
    {
        if (SettleSome(connection, transaction, plugin, subject))
            Owes?.Invoke();
    }

    /// <summary>
    /// Brings the next of what is owed to what may be found, in one piece, and carries the words that left out of the write-ahead log;
    /// whether more may be left.
    /// </summary>
    public bool SettlePiece()
    {
        // Behind the act that owes it, which may still be under way.
        using var held = Hold();
        using var connection = Open();
        using (var owed = Command(connection, "SELECT 1 FROM past_owed LIMIT 1"))
            if (owed.ExecuteScalar() is null)
                return _logHolds && !LogCleared(connection);
        Prepare(connection);
        bool more;
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            more = SettleSome(connection, transaction, null, null);
            transaction.Commit();
        }

        return !LogCleared(connection) || more;
    }

    /// <summary>
    /// Carries what a committed erase overwrote out of the write-ahead log: now, or, while someone still reads what stood before, as soon
    /// as they are through.
    /// </summary>
    public void ClearLog(SqliteConnection connection)
    {
        if (!LogCleared(connection))
            Owes?.Invoke();
    }

    private bool LogCleared(SqliteConnection connection)
    {
        using var clear = Command(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        _logHolds = clear.ExecuteScalar() is not 0L;
        return !_logHolds;
    }

    private bool SettleSome(SqliteConnection connection, SqliteTransaction transaction, string? plugin, string? subject)
    {
        var clock = Stopwatch.StartNew();
        var now = _clock.GetUtcNow();
        foreach (var (failed, at) in _unsettled)
            if (now - at >= PastRunner.TriedAgainAfter)
                _unsettled.TryRemove(failed, out _);
        var owed = new List<(string Plugin, string Subject, long Id)>();
        using (var read = Command(connection,
            $"SELECT plugin, subject, record_id FROM past_owed WHERE ($plugin IS NULL OR plugin = $plugin AND subject = $subject) ORDER BY record_id DESC LIMIT {MostTurns + _unsettled.Count}",
            ("$plugin", plugin), ("$subject", subject)))
        using (var reader = read.ExecuteReader())
            while (reader.Read())
                if ((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) is var one && !_unsettled.ContainsKey(one))
                    owed.Add(one);

        var views = new Dictionary<(string, string), View>();
        var done = 0;
        foreach (var one in owed)
        {
            if (done >= LeastTurns && clock.Elapsed >= PieceTime)
                return true;
            done++;
            // One that cannot be brought there stays owed, and holds up none of the others.
            Run(connection, "SAVEPOINT past_owing");
            try
            {
                SettleOne(connection, transaction, one, views);
                Run(connection, "RELEASE past_owing");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Run(connection, "ROLLBACK TO past_owing; RELEASE past_owing");
                _unsettled[one] = now;
                _logger.LogWarning(ex, "A turn of {Agent} that left the search of past conversations could not be cleared from it yet", one.Plugin);
            }
        }

        return owed.Count >= MostTurns;
    }

    private void SettleOne(
        SqliteConnection connection, SqliteTransaction transaction, (string Plugin, string Subject, long Id) owed, Dictionary<(string, string), View> views)
    {
        var (its, person, id) = owed;
        Run(connection, "DELETE FROM past_owed WHERE plugin = $plugin AND subject = $subject AND record_id = $id", ("$plugin", its), ("$subject", person), ("$id", id));
        if (SqliteConversationStore.TurnsNamed(connection, its, [id]) is [var turn] && turn.Turn.ConversationId is var conversation)
        {
            if (!views.TryGetValue((its, conversation), out var view))
                views[(its, conversation)] = view = ViewOf(connection, its, conversation);
            if (id <= view.Through && MayEnter(connection, view, turn))
            {
                Write(connection, transaction, view, turn);
                return;
            }
        }

        _engine.ForgetItem(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(person, its), KeyOf(id));
    }

    // ---- what is read -----------------------------------------------------------------------------

    // The last entry a conversation is read through: the highest number there is when it is read whole, 0 when it is not read.
    private static long ReadThrough(SqliteConnection connection, string plugin, string conversationId)
    {
        using var read = Command(connection, "SELECT through FROM past_read WHERE plugin = $plugin AND conversation_id = $key", ("$plugin", plugin), ("$key", conversationId));
        return read.ExecuteScalar() switch { null => 0, long through => through, _ => long.MaxValue };
    }

    // Marks how far the conversation is read, and keeps the time of the oldest turn the index holds of it.
    private static void MarkRead(SqliteConnection connection, string plugin, string conversationId, DateTimeOffset? since, long? through) =>
        Run(connection,
            """
            INSERT INTO past_read (plugin, conversation_id, since, through) VALUES ($plugin, $key, $since, $through)
            ON CONFLICT (plugin, conversation_id) DO UPDATE SET since = COALESCE(since, $since), through = $through
            """,
            ("$plugin", plugin), ("$key", conversationId), ("$since", Written(since)), ("$through", through));

    private static void Unread(SqliteConnection connection, string plugin, string conversationId) =>
        Run(connection, "DELETE FROM past_read WHERE plugin = $plugin AND conversation_id = $key", ("$plugin", plugin), ("$key", conversationId));

    // Turns of the conversation came to stay out or are shown no more: the oldest it holds is found anew. While the host searches nothing it
    // is read again once it does, since nothing of it is written now.
    private void Changed(SqliteConnection connection, string plugin, string conversationId)
    {
        if (!Enabled)
        {
            Unread(connection, plugin, conversationId);
            return;
        }

        var view = ViewOf(connection, plugin, conversationId);
        if (view.Through == 0)
            return;
        DateTimeOffset? since = null;
        for (var after = 0L; since is null && SqliteConversationStore.TurnsAfter(connection, plugin, conversationId, after, 20) is { Count: > 0 } turns; after = turns[^1].Id)
        {
            since = turns.FirstOrDefault(t => t.Id <= view.Through && MayEnter(connection, view, t))?.Turn.StartedAt;
            if (turns[^1].Id > view.Through)
                break;
        }

        Run(connection, "UPDATE past_read SET since = $since WHERE plugin = $plugin AND conversation_id = $key",
            ("$plugin", plugin), ("$key", conversationId), ("$since", Written(since)));
    }

    private static string? Written(DateTimeOffset? at) => at?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
