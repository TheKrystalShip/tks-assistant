using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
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
/// turn, the person's message and the reply under its conversation's title. Every way a turn enters or leaves runs in the
/// transaction of the act that causes it, so nothing a person took back, deleted or had forgotten is found for a moment after.
/// </summary>
/// <remarks>
/// <para>
/// <b>What enters</b> is a turn that ended, that the person started, in a conversation of theirs that is no sub-agent's. Results of
/// tools never do. A turn a branch inherits belongs to the conversation it was made from.
/// </para>
/// <para>
/// <b>What stays out for good</b> is remembered by its id alone, without a reason (<c>past_out</c>): a turn that opened a private entry or
/// in which an entry was forgotten; and, when an entry is forgotten or made private, the turn it came from, every turn that saved it,
/// read it with <c>recall</c> or had it beside its message, and every turn that was shown one of those by this search, since its reply may
/// repeat it. An id goes when its turn leaves the log. It is remembered while the search is off as well, or switching it on would
/// bring the turn back.
/// </para>
/// <para>
/// <b>A title is the person's words too:</b> it is the conversation's first message. When the turn that gives it stays out, the other
/// turns of the conversation are indexed under no title.
/// </para>
/// <para>
/// <c>past_read</c> holds the conversations whose stored turns have been read, with the time of the oldest the index holds of each; a
/// conversation without a row is read by <see cref="PastRunner"/>. A row under the person's own scope says that what they had forgotten
/// before their conversations were searched has been kept out. <c>past_off</c> holds the switches that are off.
/// </para>
/// </remarks>
internal sealed class PastIndex : ITurnIndex
{
    private readonly EmbeddingEngine _engine;
    private readonly PastOptions _options;
    private readonly ILogger<PastIndex> _logger;
    private readonly string _connectionString;

    public PastIndex(EmbeddingEngine engine, HarnessState state, IOptions<HarnessOptions> options, ILogger<PastIndex> logger)
    {
        _engine = engine;
        _options = options.Value.PastConversations;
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
                plugin          TEXT NOT NULL,
                conversation_id TEXT NOT NULL,
                since           TEXT,
                PRIMARY KEY (plugin, conversation_id)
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
        // What goes wrong here is undone alone and leaves the conversation to be read again: the turn is recorded whatever happens.
        Run(connection, "SAVEPOINT past_turn");
        try
        {
            Record(connection, transaction, plugin, conversationId, recordId);
            Run(connection, "RELEASE past_turn");
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "A turn of {Agent} was recorded and not put into the search of past conversations", plugin);
            Run(connection, "ROLLBACK TO past_turn; RELEASE past_turn");
            Unread(connection, plugin, conversationId);
        }
    }

    private void Record(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long recordId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named
            || SqliteConversationStore.TurnsNamed(connection, plugin, [recordId]) is not [var turn])
            return;

        // While the turn ran it stood under the entry of its start: what was kept out there is kept out.
        if (StaysOut(connection, plugin, turn, Left(connection, plugin, named.Subject)))
        {
            KeepOut(connection, plugin, conversationId, recordId);
            // What it was shown left while it ran, after what it had written so far was rewritten.
            CutShown(connection, plugin, conversationId, [.. ShownIn(turn.Turn).Where(shown => IsOut(connection, plugin, shown))]);
            return;
        }

        if (!Searched(connection, plugin, named.Subject) || !IsOfPerson(turn) || SqliteConversationStore.IsSubagentOf(connection, plugin, conversationId))
            return;

        // A conversation is in the search whole or not at all: one that has not been read is read now, this turn with it.
        if (!IsRead(connection, plugin, conversationId))
        {
            KeepOutForgotten(connection, transaction, plugin, named.Subject);
            Read(connection, transaction, plugin, conversationId);
            return;
        }

        Write(connection, transaction, plugin, named.Subject, conversationId, turn, TitleOf(connection, plugin, conversationId));
        MarkRead(connection, plugin, conversationId, turn.Turn.StartedAt);
    }

    public void Rewound(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long throughRecordId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named)
            return;
        using (var gone = Command(connection,
            "SELECT id FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $key AND kind = 'turn' AND id > $id",
            ("$plugin", plugin), ("$key", conversationId), ("$id", throughRecordId)))
            foreach (var id in Ids(gone))
                Remove(connection, transaction, plugin, named.Subject, id);
        ReadAgain(connection, transaction, plugin, conversationId);
    }

    public void Deleted(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId)
    {
        if (ConversationKeys.Split(conversationId) is not { } named)
            return;
        _engine.ForgetItems(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(named.Subject, plugin), conversationId);
        // A message that brings the conversation back has it read again, without what was kept out of it.
        Unread(connection, plugin, conversationId);
    }

    /// <summary>Everything of the person's under the agent leaves: the caller erases what this keeps beside the index.</summary>
    public void Erased(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject) =>
        _engine.ForgetItems(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(subject, plugin));

    // ---- the acts of the memory -------------------------------------------------------------------

    /// <summary>
    /// What an entry of the person's memory said is not to be found any more: it was forgotten, or made private. The turns that hold it
    /// are kept out, and what a turn of the search showed of them is cut from the conversations that read it. The entries a memory review
    /// took out for this one go with it, since it says what became of them: those a review took out as it saved it, and those taken out for
    /// what was said in a turn it came from.
    /// </summary>
    /// <param name="origins">Where each write of the entry came from.</param>
    public void EntryLeft(
        SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject, string key, IReadOnlyList<MemoryOrigin> origins)
    {
        var prefix = ConversationKeys.PrefixOf(subject);
        var leaving = new Dictionary<long, string>();
        var tidied = SqliteMemoryStore.Tidied(connection, subject, plugin);
        var reviews = tidied.Count == 0 ? [] : SqliteConversationStore.ReviewsThatTookOut(connection, plugin, prefix);

        var going = new List<string> { key };
        for (var i = 0; i < going.Count; i++)
        {
            var entry = going[i];

            // The turn each write came from: the one its source names, or, for a line a review saved, the one the review names.
            var from = new HashSet<long>();
            foreach (var origin in (i == 0 ? origins : []).Concat(tidied.GetValueOrDefault(entry) ?? [])
                .Concat(SqliteConversationStore.ReviewedSources(connection, plugin, prefix, entry)))
                if (origin is { ConversationId: { } conversation, Source: { } source }
                    && SqliteConversationStore.TurnOf(connection, plugin, conversation, source) is { } turn
                    && turn.Turn.ConversationId.StartsWith(prefix, StringComparison.Ordinal))
                {
                    leaving[turn.Id] = turn.Turn.ConversationId;
                    from.Add(turn.Id);
                }

            // Every turn that saved it, read it or had it beside its message.
            foreach (var turn in SqliteConversationStore.TurnsHolding(connection, plugin, prefix, [Named(entry), RecallTool.KeyMark(entry)]))
                if (Holds(turn.Turn, entry))
                {
                    leaving[turn.Id] = turn.Turn.ConversationId;
                    if (Saved(turn.Turn, entry))
                        from.Add(turn.Id);
                }

            // The conversations that read a line a review took out hold it still; from here on it is as forgotten as any.
            if (tidied.ContainsKey(entry))
            {
                SqliteConversationStore.RewriteShown(
                    connection, plugin, prefix, [RecallTool.KeyMark(entry)], text => text, call => Showed(call, entry)
                        ? call with { Summary = ForgettingMemoryStore.Redacted, Read = null }
                        : call);
                SqliteMemoryStore.ForgetTidied(connection, subject, plugin, entry);
            }

            foreach (var (conversation, review) in reviews)
                foreach (var line in review.Forgotten)
                    if (tidied.ContainsKey(line.Key) && !going.Contains(line.Key)
                        && (review.Remembered.Any(saved => saved.Key == entry)
                            || line.Source is { } reason && SqliteConversationStore.TurnOf(connection, plugin, conversation, reason) is { } said && from.Contains(said.Id)))
                        going.Add(line.Key);
        }

        // Every turn this search showed one of them to, and every turn it then showed that one to.
        for (IReadOnlyCollection<long> last = [.. leaving.Keys]; last.Count > 0;)
        {
            var next = new List<long>();
            foreach (var turn in SqliteConversationStore.TurnsHolding(
                connection, plugin, prefix, [.. last.SelectMany(id => new[] { PastQuotes.Mark(id), $"\"recordId\":{id}," })]))
                if (!leaving.ContainsKey(turn.Id) && ShownIn(turn.Turn).Any(last.Contains))
                {
                    leaving[turn.Id] = turn.Turn.ConversationId;
                    next.Add(turn.Id);
                }

            last = next;
        }

        if (leaving.Count == 0)
            return;
        foreach (var (id, conversation) in leaving)
            KeepOut(connection, plugin, conversation, id);
        foreach (var id in leaving.Keys)
            Remove(connection, transaction, plugin, subject, id);
        CutShown(connection, plugin, prefix, leaving.Keys);

        // The conversation's other turns may have stood under a title that says it.
        foreach (var conversation in leaving.Values.Distinct(StringComparer.Ordinal))
            ReadAgain(connection, transaction, plugin, conversation);
    }

    /// <summary>
    /// Forgets the entries memory reviews took out that held <paramref name="words"/>, as their reviews name them: what was said of them is
    /// not to be found any more either. Answers their lines.
    /// </summary>
    public IReadOnlyList<ReviewedMemory> ForgetTidied(string plugin, string subject, string words)
    {
        if (words.Length == 0)
            return [];
        using (var connection = Open())
            if (SqliteMemoryStore.Tidied(connection, subject, plugin).Count == 0)
                return [];

        var forgotten = new List<ReviewedMemory>();
        InTransaction((connection, transaction) =>
        {
            foreach (var line in SqliteConversationStore.ReviewsThatTookOut(connection, plugin, ConversationKeys.PrefixOf(subject)).SelectMany(r => r.Review.Forgotten))
                if (line.Text.Contains(words, StringComparison.OrdinalIgnoreCase) && SqliteMemoryStore.Tidied(connection, subject, plugin).ContainsKey(line.Key))
                {
                    EntryLeft(connection, transaction, plugin, subject, line.Key, []);
                    forgotten.Add(line);
                }
        }, erases: true);
        return forgotten;
    }

    // Takes the excerpts of the turns out of what the conversations whose key begins with the prefix were shown.
    private static void CutShown(SqliteConnection connection, string plugin, string prefix, IReadOnlyCollection<long> ids)
    {
        if (ids.Count > 0)
            SqliteConversationStore.RewriteShown(
                connection, plugin, prefix, [.. ids.Select(PastQuotes.Mark)], text => PastQuotes.Without(text, ids),
                call => call.Name.Name != BaseTools.SearchConversations ? call : Without(call, ids));
    }

    // A result of the search without the excerpts of the turns, counting what is left.
    private static RecordedToolCall Without(RecordedToolCall call, IReadOnlyCollection<long> ids)
    {
        var text = PastQuotes.Without(call.Summary, ids);
        return text == call.Summary
            ? call
            : call with
            {
                Summary = text,
                Read = call.Read is { } read ? PastQuotes.Without(read, ids) : null,
                Outcome = PastTurns.Number(PastQuotes.TurnsIn(text).Count),
            };
    }

    // ---- what is found ---------------------------------------------------------------------------

    /// <summary>
    /// The turns of <paramref name="ids"/> that may be found now, as the log holds them: the person's own with the agent, shown by a
    /// conversation that is not deleted, and not kept out. What the index holds is already that; a turn that left it between a search
    /// and its answer is left out here.
    /// </summary>
    public IReadOnlyList<SaidTurn> Standing(string plugin, string subject, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return [];
        using var connection = Open();
        return [.. SqliteConversationStore.TurnsNamed(connection, plugin, ids).Where(t => MayBeFound(connection, plugin, subject, t)).Select(SaidOf)];
    }

    /// <summary>
    /// The turns of the conversation that holds <paramref name="id"/> that may be found, oldest first; none when that turn itself may not be.
    /// </summary>
    public IReadOnlyList<SaidTurn> Around(string plugin, string subject, long id)
    {
        using var connection = Open();
        return SqliteConversationStore.TurnsNamed(connection, plugin, [id]) is [var turn] && MayBeFound(connection, plugin, subject, turn)
            ? [.. SqliteConversationStore.TurnsShown(connection, plugin, turn.Turn.ConversationId)
                .Where(t => IsOfPerson(t) && !IsOut(connection, plugin, t.Id)).Select(SaidOf)]
            : [];
    }

    private static bool MayBeFound(SqliteConnection connection, string plugin, string subject, LoggedTurn turn) =>
        turn.Turn.ConversationId is var conversation && conversation.StartsWith(ConversationKeys.PrefixOf(subject), StringComparison.Ordinal)
        && IsOfPerson(turn) && !IsOut(connection, plugin, turn.Id)
        && !SqliteConversationStore.IsDeleted(connection, plugin, conversation)
        && !SqliteConversationStore.IsTakenBack(connection, plugin, conversation, turn.Id)
        && !SqliteConversationStore.IsSubagentOf(connection, plugin, conversation);

    private static SaidTurn SaidOf(LoggedTurn turn) =>
        new(turn.Id, turn.Turn.ConversationId, turn.Turn.StartedAt, SaidIn(turn.Turn), turn.Turn.Final?.Trim() ?? "");

    /// <summary>
    /// The past turns a turn was recorded with, as a surface shows them: their conversations as they stand now. One of a deleted conversation
    /// is named as that; one its conversation shows no more names the conversation alone; one that is not to be found any more is left out.
    /// </summary>
    public IReadOnlyList<PastTurn> Shown(string plugin, string subject, IReadOnlyList<PastTurnRecord>? found)
    {
        if (found is not { Count: > 0 })
            return [];
        using var connection = Open();
        var shown = new List<PastTurn>();
        foreach (var past in found)
        {
            var held = SqliteConversationStore.TurnsNamed(connection, plugin, [past.RecordId]).SingleOrDefault();
            var deleted = SqliteConversationStore.IsDeleted(connection, plugin, past.ConversationId);
            if (held is not null && IsOut(connection, plugin, held.Id))
                continue;
            var takenBack = held is not null && SqliteConversationStore.IsTakenBack(connection, plugin, past.ConversationId, held.Id);
            var said = held is null || deleted || takenBack || !Searched(connection, plugin, subject) ? null
                : SaidIn(held.Turn) is { Length: > 0 } words ? words : held.Turn.Final?.Trim();
            shown.Add(new PastTurn
            {
                ConversationId = ConversationKeys.IdOf(subject, past.ConversationId),
                RecordId = takenBack ? null : past.RecordId,
                Title = held is null ? "" : NameOf(connection, plugin, past.ConversationId),
                At = past.At,
                Said = said is { Length: > 0 } ? ConversationTitle.Shorten(said) : null,
                Deleted = deleted ? true : null,
            });
        }

        return shown;
    }

    // ---- the switch and the reading of what is stored ----------------------------------------------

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
        _engine.ForgetItems(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(subject, plugin));
        Run(connection, "DELETE FROM past_read WHERE plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix",
            ("$plugin", plugin), ("$prefix", ConversationKeys.PrefixOf(subject)));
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
        var waiting = stored.Count(c => !IsRead(connection, plugin, c.ConversationId));
        return new PastConversations
        {
            On = true,
            Conversations = held,
            Since = since,
            Reading = waiting == 0 ? null : new PastReading { Read = stored.Count - waiting, Of = stored.Count },
        };
    }

    /// <summary>
    /// The conversations whose stored turns are not read yet, with how many each holds, the one something was last said in first; of one person under one agent, or of everyone.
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
        return [.. SqliteConversationStore.ConversationsWithTurns(connection, plugin, subject is null ? null : ConversationKeys.PrefixOf(subject))
            .Where(c => ConversationKeys.Split(c.ConversationId) is { } named && !off.Contains((c.Plugin, named.Subject))
                && !IsRead(connection, c.Plugin, c.ConversationId))];
    }

    /// <summary>
    /// Reads one stored conversation into the search, in one transaction, unless it has been read, was deleted or is not searched
    /// by now. Answers how many turns it holds.
    /// </summary>
    public int ReadStored(string plugin, string conversationId)
    {
        var read = 0;
        InTransaction((connection, transaction) =>
        {
            if (ConversationKeys.Split(conversationId) is not { } named || !Enabled || !Searched(connection, plugin, named.Subject)
                || IsRead(connection, plugin, conversationId) || SqliteConversationStore.IsDeleted(connection, plugin, conversationId)
                || SqliteConversationStore.IsSubagentOf(connection, plugin, conversationId))
                return;
            KeepOutForgotten(connection, transaction, plugin, named.Subject);
            read = Read(connection, transaction, plugin, conversationId);
        }, erases: false);
        return read;
    }

    // What the person had forgotten or made private before their conversations were searched: the entry's text is gone with where it
    // came from, and the turns that saved it, read it or were given it still name its key.
    private void KeepOutForgotten(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject)
    {
        var scope = ConversationKeys.ScopeOf(subject);
        if (IsRead(connection, plugin, scope))
            return;
        foreach (var key in Left(connection, plugin, subject))
            EntryLeft(connection, transaction, plugin, subject, key, []);
        MarkRead(connection, plugin, scope, null);
    }

    // The keys of the entries that were forgotten and written no more, and of those that are private. One that was taken out because it no
    // longer held is neither.
    private static List<string> Left(SqliteConnection connection, string plugin, string subject)
    {
        using var left = Command(connection,
            """
            SELECT memory_key FROM (
                SELECT memory_key, kind, payload, ROW_NUMBER() OVER (PARTITION BY memory_key ORDER BY created_at DESC, id DESC) AS n
                FROM memory_entries WHERE plugin = $plugin AND person = $subject)
            WHERE n = 1 AND CASE kind WHEN 'write' THEN json_extract(payload, '$.private') = 1 ELSE kind <> 'tidied' END
            """,
            ("$plugin", plugin), ("$subject", subject));
        var keys = new List<string>();
        using var reader = left.ExecuteReader();
        while (reader.Read())
            keys.Add(reader.GetString(0));
        return keys;
    }

    // Brings what the search holds of a conversation to what the conversation shows now.
    private void ReadAgain(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId)
    {
        if (IsRead(connection, plugin, conversationId))
            Read(connection, transaction, plugin, conversationId);
        else
            _engine.ForgetItems(
                connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(ConversationKeys.Split(conversationId)!.Value.Subject, plugin), conversationId);
    }

    // Puts every turn the conversation shows, and that may be found, into the search as it stands, and takes the others out.
    private int Read(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId)
    {
        var subject = ConversationKeys.Split(conversationId)!.Value.Subject;
        var turns = SqliteConversationStore.TurnsShown(connection, plugin, conversationId);
        var left = Left(connection, plugin, subject);
        foreach (var turn in turns)
            if (turn.Ended && StaysOut(connection, plugin, turn, left))
                KeepOut(connection, plugin, conversationId, turn.Id);

        var title = TitleOf(connection, plugin, conversationId);
        DateTimeOffset? since = null;
        var written = 0;
        foreach (var turn in turns.Where(t => t.Ended))
        {
            if (!Searched(connection, plugin, subject) || !IsOfPerson(turn) || IsOut(connection, plugin, turn.Id))
            {
                Remove(connection, transaction, plugin, subject, turn.Id);
                continue;
            }

            Write(connection, transaction, plugin, subject, conversationId, turn, title);
            since ??= turn.Turn.StartedAt;
            written++;
        }

        Unread(connection, plugin, conversationId);
        MarkRead(connection, plugin, conversationId, since);
        return written;
    }

    // ---- what a turn is ---------------------------------------------------------------------------

    // A turn the person started that says something.
    private static bool IsOfPerson(LoggedTurn turn) =>
        turn is { Ended: true, Turn: { Source: null, Unattended: not true } } && TextOf(turn.Turn).Length > 0;

    /// <summary>What a turn says as it is searched: what the person wrote, what they sent while it ran, and the reply.</summary>
    internal static string TextOf(ConversationTurnRecord turn) => $"{SaidIn(turn)}\n{turn.Final?.Trim()}".Trim();

    /// <summary>What the person wrote in the turn.</summary>
    internal static string SaidIn(ConversationTurnRecord turn) =>
        string.Join('\n', new[] { turn.UserPrompt }.Concat((turn.Steers ?? []).Select(s => s.Text)).Select(t => t.Trim()).Where(t => t.Length > 0));

    // Whether the turn itself says that what it holds is not to be found: it opened a private entry, an entry was forgotten in it, or
    // it read one that has been forgotten or made private since.
    private static bool Tells(ConversationTurnRecord turn) => turn.Tools.Any(call => !call.IsError && (call.Name.Name switch
    {
        BaseTools.Recall => RecallTool.OpenedPrivate(call.Summary) || call.Summary is ForgettingMemoryStore.Redacted or ForgettingMemoryStore.Sealed,
        BaseTools.Forget => call.Card is not null,
        _ => false,
    }));

    // Whether the turn is not to be found: it says so itself, it was kept out while it ran, it held an entry that has left the memory, or
    // the search showed it a turn that is not to be found.
    private static bool StaysOut(SqliteConnection connection, string plugin, LoggedTurn turn, IReadOnlyList<string> left) =>
        Tells(turn.Turn) || left.Any(key => Holds(turn.Turn, key))
        || SqliteConversationStore.StartOf(connection, plugin, turn.Turn) is { } start && IsOut(connection, plugin, start)
        || ShownIn(turn.Turn).Any(shown => IsOut(connection, plugin, shown));

    // Whether the turn saved the entry, read it, or had it beside its message.
    private static bool Holds(ConversationTurnRecord turn, string key) =>
        turn.Memories?.Any(m => !m.Knowledge && m.Key == key) == true
        || turn.Tools.Any(call => call.Name.Name switch
        {
            BaseTools.Recall => Showed(call, key),
            BaseTools.Remember or BaseTools.Forget or KeepTool.Name => call.Card?.GetRawText().Contains(Named(key), StringComparison.Ordinal) == true,
            _ => false,
        });

    // Whether the entry was written in the turn.
    private static bool Saved(ConversationTurnRecord turn, string key) => turn.Tools.Any(call =>
        call.Name.Name is BaseTools.Remember or KeepTool.Name && call.Card?.GetRawText().Contains(Named(key), StringComparison.Ordinal) == true);

    // Whether the call read the entry: a result cut for the model shows less than the whole one it was cut from.
    private static bool Showed(RecordedToolCall call, string key) =>
        call.Name.Name == BaseTools.Recall
        && (call.Summary.Contains(RecallTool.KeyMark(key), StringComparison.Ordinal) || call.Read?.Contains(RecallTool.KeyMark(key), StringComparison.Ordinal) == true);

    // How the card of a memory tool, and an entry beside a message, name their entry where they are stored.
    private static string Named(string key) => $"\"key\":\"{key}\"";

    /// <summary>The past turns the search showed the turn: those beside its message, and those in its calls' results.</summary>
    internal static IEnumerable<long> ShownIn(ConversationTurnRecord turn) =>
        (turn.PastFound ?? []).Select(p => p.RecordId)
            .Concat(turn.Tools.Where(call => call.Name.Name == BaseTools.SearchConversations).SelectMany(call => PastQuotes.TurnsIn(call.Summary)));

    // What the conversation's turns are searched under: its first message with words, as the person's list names it; nothing when that
    // turn stays out.
    private static string TitleOf(SqliteConnection connection, string plugin, string conversationId) =>
        SqliteConversationStore.FirstAsked(connection, plugin, conversationId) is { } first && !IsOut(connection, plugin, first.Id)
            ? ConversationTitle.For(first.Turn.UserPrompt)
            : "";

    // What a surface calls the conversation: as the person's list does, but for a first message that is not to be found.
    private static string NameOf(SqliteConnection connection, string plugin, string conversationId) =>
        SqliteConversationStore.FirstAsked(connection, plugin, conversationId) is { } first && IsOut(connection, plugin, first.Id)
            ? ""
            : SqliteConversationStore.TitleIn(connection, plugin, conversationId);

    // ---- the rows ---------------------------------------------------------------------------------

    private void Write(
        SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject, string conversationId, LoggedTurn turn, string title) =>
        _engine.WriteItem(connection, transaction, new HostItem(ItemKinds.ConversationTurn, new ItemOwner(subject, plugin), KeyOf(turn.Id), title, TextOf(turn.Turn))
        {
            Subject = conversationId,
            At = turn.Turn.StartedAt,
        });

    private void Remove(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject, long id) =>
        _engine.ForgetItem(connection, transaction, ItemKinds.ConversationTurn, new ItemOwner(subject, plugin), KeyOf(id));

    /// <summary>A turn's key in the engine: its entry's id.</summary>
    internal static string KeyOf(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static void KeepOut(SqliteConnection connection, string plugin, string conversationId, long id) =>
        Run(connection, "INSERT OR IGNORE INTO past_out (plugin, conversation_id, record_id) VALUES ($plugin, $key, $id)",
            ("$plugin", plugin), ("$key", conversationId), ("$id", id));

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

    private static bool IsRead(SqliteConnection connection, string plugin, string conversationId)
    {
        using var read = Command(connection, "SELECT 1 FROM past_read WHERE plugin = $plugin AND conversation_id = $key", ("$plugin", plugin), ("$key", conversationId));
        return read.ExecuteScalar() is not null;
    }

    // Marks the conversation read, and keeps the time of the oldest turn the index holds of it.
    private static void MarkRead(SqliteConnection connection, string plugin, string conversationId, DateTimeOffset? since) =>
        Run(connection,
            """
            INSERT INTO past_read (plugin, conversation_id, since) VALUES ($plugin, $key, $since)
            ON CONFLICT (plugin, conversation_id) DO UPDATE SET since = COALESCE(since, $since)
            """,
            ("$plugin", plugin), ("$key", conversationId), ("$since", since?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));

    private static void Unread(SqliteConnection connection, string plugin, string conversationId) =>
        Run(connection, "DELETE FROM past_read WHERE plugin = $plugin AND conversation_id = $key", ("$plugin", plugin), ("$key", conversationId));

    private static List<long> Ids(SqliteCommand command)
    {
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetInt64(0));
        return ids;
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
