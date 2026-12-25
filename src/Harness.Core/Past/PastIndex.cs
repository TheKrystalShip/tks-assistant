using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// What may be found of a person's past conversations, kept in tks-embedding's engine in the conversation database: one item for each
/// turn, the person's message and the reply under its conversation's title.
/// </summary>
/// <remarks>
/// <para>
/// <b>What enters</b> is a turn that ended, that the person started, in a conversation of theirs that is no sub-agent's. Results of
/// tools never do. A turn a branch inherits belongs to the conversation it was made from, and a spoken message that a longer one took the
/// place of is found there alone.
/// </para>
/// <para>
/// <b>What stays out for good</b> is remembered by its id alone, without a reason (<c>past_out</c>): a turn that opened a private entry or
/// in which an entry was forgotten; and, when an entry is forgotten or made private, every turn that said it, saved it or was shown its
/// text, and every turn that was shown one of those by this search or goes on with one, since its reply may repeat it. An id goes when its
/// turn leaves the log. It is remembered while the search is off as well, or switching it on would bring the turn back.
/// </para>
/// <para>
/// <b>What is found is decided when it is asked for.</b> The act that takes a turn away (a forgetting, a deletion, a rewind, the switch) says
/// so in its own transaction, and no answer names a turn that may not be found (<see cref="Standing"/>). Its words leave the engine in the
/// same transaction as far as a tenth of a second takes them, since erasing one turn rewrites the index of each of its words; what is left is
/// owed (<c>past_owed</c>) and follows at once in pieces of the same length (<see cref="PastRunner"/>), so that nobody waits for a long
/// conversation. Stored conversations are read in such pieces too.
/// </para>
/// <para>
/// <b>A title is the person's words too:</b> it is the conversation's first message, and helps a search for the turns near it: the first
/// <see cref="TitledTurns"/> stand under it. When the turn that gives it stays out, they are indexed under no title.
/// </para>
/// <para>
/// <c>past_read</c> holds the conversations whose stored turns have been read, with the entry they are read through while they are not read
/// whole and the time of the oldest the index holds; a conversation without a row, or read in part, is read by <see cref="PastRunner"/>. A
/// row under the person's own scope says that what they had forgotten before their conversations were searched has been kept out. A
/// conversation that changes while the host searches nothing loses its row. <c>past_off</c> holds the switches that are off.
/// </para>
/// </remarks>
internal sealed partial class PastIndex : ITurnIndex
{
    /// <summary>How many of a conversation's turns stand under its title.</summary>
    private const int TitledTurns = 50;

    private readonly EmbeddingEngine _engine;
    private readonly PastOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PastIndex> _logger;
    private readonly string _connectionString;

    public PastIndex(EmbeddingEngine engine, HarnessState state, IOptions<HarnessOptions> options, TimeProvider clock, ILogger<PastIndex> logger)
    {
        _engine = engine;
        _options = options.Value.PastConversations;
        _clock = clock;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = state.DatabasePath, DefaultTimeout = 15 }.ToString();

        Directory.CreateDirectory(state.Directory);
        using var connection = Open();
        Run(connection,
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS past_out (
                plugin          TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                record_id       INTEGER NOT NULL,
                PRIMARY KEY (plugin, record_id)
            );
            CREATE INDEX IF NOT EXISTS ix_past_out_conversation ON past_out (plugin, conversation_id);
            CREATE TABLE IF NOT EXISTS past_read (
                plugin          TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                since           TEXT,
                through         INTEGER,
                PRIMARY KEY (plugin, conversation_id)
            );
            CREATE TABLE IF NOT EXISTS past_owed (
                plugin    TEXT    NOT NULL,
                subject   TEXT    NOT NULL,
                record_id INTEGER NOT NULL,
                PRIMARY KEY (plugin, subject, record_id)
            );
            CREATE TABLE IF NOT EXISTS past_off (
                plugin  TEXT NOT NULL,
                subject TEXT NOT NULL,
                PRIMARY KEY (plugin, subject)
            );
            """);
    }

    /// <summary>Whether this harness searches past conversations.</summary>
    public bool Enabled => _options.Enabled;

    // ---- the acts of the conversation store -------------------------------------------------------

    public IDisposable Hold()
    {
        _engine.WriteLock.Wait();
        return new Held(_engine.WriteLock);
    }

    public void Prepare(SqliteConnection connection) => _engine.PrepareConnection(connection);

    public void Recorded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long recordId)
    {
        Guarded(connection, plugin, conversationId, "What was forgotten while a turn ran could not be taken from its record",
            () => CutForgotten(connection, plugin, conversationId, recordId));
        Guarded(connection, plugin, conversationId, "A turn was recorded and not put into the search of past conversations",
            () => Record(connection, transaction, plugin, conversationId, recordId));
    }

    // The turn is recorded with what stood beside its message as it began, and an entry forgotten or made private since leaves it.
    private static void CutForgotten(SqliteConnection connection, string plugin, string conversationId, long recordId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named || SqliteConversationStore.TurnsNamed(connection, plugin, [recordId]) is not [var turn])
            return;
        foreach (var entry in SqliteMemoryStore.TakenOut(connection, named.Subject, plugin).Where(e => e.At >= turn.Turn.StartedAt))
            SqliteConversationStore.RewriteTurn(
                connection, recordId, beside => MemoryMatches.Without(beside, entry.Key),
                call => ForgottenEntry.LeftOut(call, entry.Key, entry.Forgotten ? ForgottenEntry.Redacted : ForgottenEntry.Sealed));
    }

    private void Record(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long recordId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named || SqliteConversationStore.TurnsNamed(connection, plugin, [recordId]) is not [var turn])
            return;

        // While the turn ran it stood under the entry of its start: what was kept out there is kept out.
        if (StaysOut(connection, plugin, turn, SqliteMemoryStore.TakenOut(connection, named.Subject, plugin)))
        {
            KeepOutWhole(connection, plugin, turn);
            // What it was shown left while it ran, after what it had written so far was rewritten.
            CutShown(connection, plugin, conversationId, [.. TurnFacts.ShownIn(turn.Turn).Where(shown => IsOut(connection, plugin, shown))]);
        }

        if (!Enabled)
        {
            Unread(connection, plugin, conversationId);
            return;
        }

        var view = ViewOf(connection, plugin, conversationId);
        if (!view.Searched)
            return;
        if (view.Through != long.MaxValue)
        {
            // Read from where its reading stands, which for a conversation that begins is all of it; the rest of a long one follows when
            // nobody uses the assistant.
            ReadOn(connection, transaction, view);
            return;
        }

        if (!MayEnter(connection, view, turn))
            return;
        Write(connection, transaction, view, turn);
        MarkRead(connection, plugin, conversationId, turn.Turn.StartedAt, null);
    }

    public void Rewound(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long throughRecordId) =>
        Guarded(connection, plugin, conversationId, "What a rewind took back could not be cleared from the search of past conversations", () =>
        {
            if (ConversationKeys.Split(conversationId) is not { } named)
                return;
            var gone = SqliteConversationStore.EndedAfter(connection, plugin, conversationId, throughRecordId);
            Owe(connection, plugin, named.Subject, gone);
            CutShown(connection, plugin, ConversationKeys.PrefixOf(named.Subject), gone);
            Changed(connection, plugin, conversationId);
            Settle(connection, transaction, plugin, named.Subject);
        });

    public void Superseded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, string messageId) =>
        Guarded(connection, plugin, conversationId, "A message that was said again could not be cleared from the search of past conversations", () =>
        {
            if (ConversationKeys.Split(conversationId) is not { } named)
                return;
            Owe(connection, plugin, named.Subject, [.. SqliteConversationStore.TurnsAnswering(connection, plugin, conversationId, messageId).Select(t => t.Id)]);
            Changed(connection, plugin, conversationId);
            Settle(connection, transaction, plugin, named.Subject);
        });

    public void Deleted(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named)
            return;
        // Each alone, so that what goes wrong with one leaves the rest done: what is owed is written down before anything is cut or cleared.
        IReadOnlyList<long> gone = [];
        Guarded(connection, plugin, conversationId, "What a deleted conversation said could not be written down to leave the search of past conversations", () =>
        {
            // A message that brings the conversation back has it read again, without what was kept out of it.
            Unread(connection, plugin, conversationId);
            gone = SqliteConversationStore.EndedAfter(connection, plugin, conversationId, 0);
            Owe(connection, plugin, named.Subject, gone);
        });
        Guarded(connection, plugin, conversationId, "What others were shown of a deleted conversation could not be cut from them",
            () => CutShown(connection, plugin, ConversationKeys.PrefixOf(named.Subject), gone));
        Guarded(connection, plugin, conversationId, "What a deleted conversation said could not be cleared from the search of past conversations yet",
            () => Settle(connection, transaction, plugin, named.Subject));
    }

    /// <summary>Everything of the person's under the agent leaves: the caller erases what this keeps beside the index.</summary>
    public void Erased(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject) => Empty(connection, transaction, plugin, subject);

    // Has every turn of the person's under the agent leave, and their conversations read anew should they be searched again.
    private void Empty(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject)
    {
        var prefix = ConversationKeys.PrefixOf(subject);
        Run(connection, "DELETE FROM past_read WHERE plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix", ("$plugin", plugin), ("$prefix", prefix));
        Run(connection,
            """
            INSERT OR IGNORE INTO past_owed (plugin, subject, record_id)
            SELECT plugin, $subject, id FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id >= $prefix AND conversation_id < $past AND kind = 'turn'
            """,
            ("$plugin", plugin), ("$subject", subject), ("$prefix", prefix), ("$past", ConversationKeys.PastPrefixOf(subject)));
        Settle(connection, transaction, plugin, subject);
    }

    // What the search does in an act of the conversation's is undone alone when it goes wrong, and the conversation is read again: the act
    // holds whatever happens, and what may be found is asked of the log.
    private void Guarded(SqliteConnection connection, string plugin, string conversationId, string failed, Action act)
    {
        Run(connection, "SAVEPOINT past_act");
        try
        {
            act();
            Run(connection, "RELEASE past_act");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "{Failed} ({Agent})", failed, plugin);
            Run(connection, "ROLLBACK TO past_act; RELEASE past_act");
            try
            {
                Unread(connection, plugin, conversationId);
            }
            catch (SqliteException)
            {
                // The table that says what is read is what is broken.
            }
        }
    }

    // ---- what a turn is ---------------------------------------------------------------------------

    // Whether the turn is not to be found: it says so itself, it was kept out while it ran, it was shown an entry that has been taken out
    // since, or it goes on with, or was shown, a turn that is not to be found.
    private static bool StaysOut(SqliteConnection connection, string plugin, LoggedTurn turn, IReadOnlyList<MemoryTaken> taken) =>
        TurnFacts.Tells(turn.Turn)
        || taken.Any(t => turn.Turn.StartedAt <= t.At && TurnFacts.Held(turn.Turn, t.Key))
        || turn.Turn.TurnKey is { } key && AnyOut(connection, plugin, turn.Turn.ConversationId, key)
        || turn.Turn.Continues is { } earlier && AnyOut(connection, plugin, turn.Turn.ConversationId, earlier)
        || TurnFacts.ShownIn(turn.Turn).Any(shown => IsOut(connection, plugin, shown));

    // Whether an entry of the turn, its start or its end, is kept out.
    private static bool AnyOut(SqliteConnection connection, string plugin, string conversationId, string turnKey)
    {
        using var kept = Command(connection,
            """
            SELECT 1 FROM conversation_entries e JOIN past_out o ON o.plugin = e.plugin AND o.record_id = e.id
            WHERE e.plugin = $plugin AND e.conversation_id = $key AND e.kind IN ('started', 'step', 'result', 'turn')
              AND json_extract(e.payload, '$.turnKey') = $turn LIMIT 1
            """,
            ("$plugin", plugin), ("$key", conversationId), ("$turn", turnKey));
        return kept.ExecuteScalar() is not null;
    }

    /// <summary>A conversation as a piece of work finds it.</summary>
    /// <param name="Searched">Whether its turns may be found at all: the host and the person search, and it is neither deleted nor a sub-agent's.</param>
    /// <param name="Through">The last entry it is read through; the highest number there is when it is read whole, 0 when it is not read.</param>
    /// <param name="Title">What its first turns stand under: its first message with words, as the person's list names it; nothing when that turn stays out.</param>
    /// <param name="TitledThrough">The last entry that stands under the title.</param>
    private sealed record View(string Plugin, string Key, string Subject, bool Searched, long Through, string Title, long TitledThrough);

    private View ViewOf(SqliteConnection connection, string plugin, string conversationId)
    {
        var subject = ConversationKeys.Split(conversationId)!.Value.Subject;
        var searched = Searched(connection, plugin, subject)
            && !SqliteConversationStore.IsDeleted(connection, plugin, conversationId) && !SqliteConversationStore.IsSubagentOf(connection, plugin, conversationId);
        return new View(plugin, conversationId, subject, searched, ReadThrough(connection, plugin, conversationId),
            searched && SqliteConversationStore.FirstAsked(connection, plugin, conversationId) is { } first && !IsOut(connection, plugin, first.Id)
                ? ConversationTitle.For(first.Turn.UserPrompt) : "",
            searched ? SqliteConversationStore.TurnInPlace(connection, plugin, conversationId, TitledTurns) ?? long.MaxValue : 0);
    }

    // Whether a turn of the conversation may be found, read so far or not.
    private static bool MayEnter(SqliteConnection connection, View view, LoggedTurn turn) =>
        view.Searched && TurnFacts.IsOfPerson(turn) && !IsOut(connection, view.Plugin, turn.Id)
        && !SqliteConversationStore.IsTakenBack(connection, view.Plugin, view.Key, turn.Id)
        && !SqliteConversationStore.IsSuperseded(connection, view.Plugin, turn.Turn);

    // ---- the rows ---------------------------------------------------------------------------------

    private void Write(SqliteConnection connection, SqliteTransaction transaction, View view, LoggedTurn turn) =>
        _engine.WriteItem(connection, transaction, new HostItem(
            ItemKinds.ConversationTurn, new ItemOwner(view.Subject, view.Plugin), KeyOf(turn.Id), turn.Id <= view.TitledThrough ? view.Title : "", TurnFacts.TextOf(turn.Turn))
        {
            Subject = view.Key,
            At = turn.Turn.StartedAt,
        });

    /// <summary>A turn's key in the engine: its entry's id.</summary>
    internal static string KeyOf(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static void KeepOut(SqliteConnection connection, string plugin, string conversationId, long id) =>
        Run(connection, "INSERT OR IGNORE INTO past_out (plugin, conversation_id, record_id) VALUES ($plugin, $key, $id)",
            ("$plugin", plugin), ("$key", conversationId), ("$id", id));

    // Keeps a turn out with the shorter messages it took the place of, whose words it says.
    private static void KeepOutWhole(SqliteConnection connection, string plugin, LoggedTurn turn)
    {
        foreach (var one in SqliteConversationStore.TurnsReplacedBy(connection, plugin, turn.Turn).Prepend(turn))
            KeepOut(connection, plugin, one.Turn.ConversationId, one.Id);
    }

    /// <summary>Whether the turn stays out of the search.</summary>
    internal static bool IsOut(SqliteConnection connection, string plugin, long id)
    {
        using var kept = Command(connection, "SELECT 1 FROM past_out WHERE plugin = $plugin AND record_id = $id", ("$plugin", plugin), ("$id", id));
        return kept.ExecuteScalar() is not null;
    }

    private bool Searched(SqliteConnection connection, string plugin, string subject)
    {
        if (!Enabled)
            return false;
        using var off = Command(connection, "SELECT 1 FROM past_off WHERE plugin = $plugin AND subject = $subject", ("$plugin", plugin), ("$subject", subject));
        return off.ExecuteScalar() is null;
    }

    private void InTransaction(Action<SqliteConnection, SqliteTransaction> work, bool erases)
    {
        using var held = Hold();
        using var connection = Open();
        Prepare(connection);
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            work(connection, transaction);
            transaction.Commit();
        }

        if (erases)
            EmbeddingEngine.Checkpoint(connection);
    }

    /// <summary>A connection to the conversation database.</summary>
    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        command.ExecuteNonQuery();
    }

    // A command joins the transaction its connection is in.
    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private sealed class Held(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
