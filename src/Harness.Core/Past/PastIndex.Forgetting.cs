using System.Text.Json;

using Microsoft.Data.Sqlite;

using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

// What a forgotten entry takes with it, and what is cut out of the conversations that were shown it.
internal sealed partial class PastIndex
{
    // How far back in its conversation the harness looks for the turn that said what a later message had saved.
    private const int SayersBack = 20;

    // The longest text of an entry whose every word is looked for: a page or a long answer is known by its line.
    private const int LongestLine = 400;

    /// <summary>
    /// An entry was forgotten or made private: what showed it is rewritten, and every turn that said it, saved it or was shown its text is
    /// not to be found any more, nor one that goes on with such a turn or that this search showed one to. In the transaction that takes the
    /// entry out of the memory.
    /// </summary>
    public void EntryLeft(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject, MemoryLeft left)
    {
        var prefix = ConversationKeys.PrefixOf(subject);
        var leaving = new Dictionary<long, LoggedTurn>();
        if (left.Asked is { } asked && TurnFrom(connection, plugin, prefix, asked) is { } asking)
            leaving[asking.Id] = asking;

        var tidied = SqliteMemoryStore.Tidied(connection, subject, plugin);
        var reviews = tidied.Count == 0 ? [] : SqliteConversationStore.ReviewsThatTookOut(connection, plugin, prefix);
        var going = new List<string> { left.Key };
        for (var i = 0; i < going.Count; i++)
        {
            var key = going[i];
            List<(MemoryOrigin Origin, string Text)> writes =
            [
                .. i == 0 ? left.Writes.Select(w => (w.Origin, w.Text)) : [],
                .. (tidied.GetValueOrDefault(key) ?? []).Select(origin => (origin, "")),
                .. SqliteConversationStore.ReviewedSources(connection, plugin, prefix, key),
            ];
            var from = new HashSet<long>();
            void Came(LoggedTurn turn, string? kind, string text)
            {
                leaving[turn.Id] = turn;
                from.Add(turn.Id);
                foreach (var saying in SayersOf(connection, plugin, prefix, turn, kind, text).Turns)
                    leaving[saying.Id] = saying;
            }

            foreach (var (origin, text) in writes)
                if (TurnFrom(connection, plugin, prefix, origin) is { } turn)
                    Came(turn, origin.Source?.Kind, text);

            List<string> lines = [.. writes.Select(w => FirstLine(w.Text)).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)];
            foreach (var turn in SqliteConversationStore.TurnsHolding(connection, plugin, prefix,
                [.. TurnFacts.MarksOf(key), .. lines.Select(l => JsonEncodedText.Encode(TurnFacts.AlreadySaved + l).ToString())]))
                if (TurnFacts.Held(turn.Turn, key, lines))
                {
                    leaving[turn.Id] = turn;
                    foreach (var saved in TurnFacts.LinesSaved(turn.Turn).Where(l => l.Key == key))
                        Came(turn, MemorySource.Message, saved.Text);
                }

            // The conversations that read a line a review took out hold it still; from here on it is as forgotten as any.
            var reads = i > 0 || left.Forgotten ? ForgottenEntry.Redacted : ForgottenEntry.Sealed;
            SqliteConversationStore.RewriteShown(
                connection, plugin, prefix, ForgottenEntry.MarksOf(key), beside => MemoryMatches.Without(beside, key), call => ForgottenEntry.LeftOut(call, key, reads));
            if (tidied.ContainsKey(key))
                SqliteMemoryStore.ForgetTidied(connection, subject, plugin, key);

            foreach (var (conversation, review) in reviews)
                foreach (var line in review.Forgotten)
                    if (tidied.ContainsKey(line.Key) && !going.Contains(line.Key)
                        && (review.Remembered.Any(saved => saved.Key == key)
                            || line.Source is { } reason && SqliteConversationStore.TurnOf(connection, plugin, conversation, reason) is { } said && from.Contains(said.Id)))
                        going.Add(line.Key);
        }

        Follow(connection, plugin, prefix, leaving);
        if (leaving.Count == 0)
            return;

        CutShown(connection, plugin, prefix, leaving.Keys);
        Leave(connection, plugin, subject, leaving.Values);
        Settle(connection, transaction, plugin, subject);
    }

    // Keeps the turns out for good, and has their words owed to leave.
    private void Leave(SqliteConnection connection, string plugin, string subject, IReadOnlyCollection<LoggedTurn> leaving)
    {
        foreach (var turn in leaving)
            KeepOut(connection, plugin, turn.Turn.ConversationId, turn.Id);
        Owe(connection, plugin, subject, [.. leaving.Select(t => t.Id)]);
        foreach (var conversation in leaving.Select(t => t.Turn.ConversationId).Distinct(StringComparer.Ordinal))
        {
            // The turns that stood under a title that says it are written anew without one.
            if (SqliteConversationStore.FirstAsked(connection, plugin, conversation) is { } first && leaving.Any(t => t.Id == first.Id))
                Owe(connection, plugin, subject, [.. SqliteConversationStore.TurnsAfter(connection, plugin, conversation, 0, TitledTurns).Select(t => t.Id)]);
            Changed(connection, plugin, conversation);
        }
    }

    // Adds to the turns that leave every turn that goes on with one of them, whose message one of them took the place of, or that this search
    // showed one of them to, and every turn that follows those.
    private static void Follow(SqliteConnection connection, string plugin, string prefix, Dictionary<long, LoggedTurn> leaving)
    {
        for (IReadOnlyList<LoggedTurn> last = [.. leaving.Values]; last.Count > 0;)
        {
            var ids = last.Select(t => t.Id).ToHashSet();
            var keys = last.Select(t => t.Turn.TurnKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var next = new List<LoggedTurn>();
            foreach (var turn in SqliteConversationStore.TurnsHolding(connection, plugin, prefix, [.. ids.SelectMany(TurnFacts.MarksOf), .. keys.Select(TurnFacts.ContinuesMark)])
                .Where(t => TurnFacts.ShownIn(t.Turn).Any(ids.Contains) || t.Turn.Continues is { } earlier && keys.Contains(earlier))
                .Concat(last.SelectMany(t => SqliteConversationStore.TurnsReplacedBy(connection, plugin, t.Turn))))
                if (leaving.TryAdd(turn.Id, turn))
                    next.Add(turn);
            last = next;
        }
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
                    EntryLeft(connection, transaction, plugin, subject, new MemoryLeft(line.Key, [], Forgotten: true));
                    forgotten.Add(line);
                }
        }, erases: true);
        return forgotten;
    }

    /// <summary>
    /// Which of the person's entries a past conversation may still hold once they are forgotten: one with a write whose turn is not known,
    /// or whose turn does not say what it had saved, so that the turn that said it is a guess.
    /// </summary>
    public IReadOnlySet<string> MayHold(string plugin, string subject, string? only = null)
    {
        using var connection = Open();
        var prefix = ConversationKeys.PrefixOf(subject);
        var holding = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, writes) in SqliteMemoryStore.Written(connection, subject, plugin, only))
            if (writes.Any(Unsure))
                holding.Add(key);
        return holding;

        bool Unsure(MemoryWritten write) =>
            write.Origin is not { ConversationId: { } conversation, Source: { RecordId: not null } or { MessageId: not null } } || ConversationKeys.Split(conversation) is null
            || TurnFrom(connection, plugin, prefix, write.Origin) is { } turn && SayersOf(connection, plugin, prefix, turn, write.Origin.Source.Kind, write.Text).Guessed;
    }

    // The turn of the person's that a write came from; null when it names none, or the log holds it no more.
    private static LoggedTurn? TurnFrom(SqliteConnection connection, string plugin, string prefix, MemoryOrigin origin) =>
        origin is { ConversationId: { } conversation, Source: { } source }
        && SqliteConversationStore.TurnOf(connection, plugin, conversation, source) is { } turn
        && turn.Turn.ConversationId.StartsWith(prefix, StringComparison.Ordinal) ? turn : null;

    // The turns that said a line, beside the one it was saved from, when that one's message does not hold all of it, among the last turns of
    // the conversation and the past turns they were shown. A code of the line that is missing takes every turn that holds it. The turn that
    // said the names and words that are missing is the nearest that holds them, and the same of a small figure, each with the past turn it
    // had them from. A message as bare as "yes, remember that" answers the turn before, which leaves whatever it holds; an answer or a
    // result says a thing by itself.
    private static (IReadOnlyList<LoggedTurn> Turns, bool Guessed) SayersOf(
        SqliteConnection connection, string plugin, string prefix, LoggedTurn turn, string? kind, string text)
    {
        // A picture or a file says what the line holds.
        if (turn.Turn.Attachments is { Count: > 0 })
            return ([], false);
        var missing = SaidWords.Of(text.Length <= LongestLine ? text : FirstLine(text), TurnFacts.SaidIn(turn.Turn));
        if (!missing.Unsaid)
            return ([], false);

        List<LoggedTurn> before = [.. SqliteConversationStore.TurnsBefore(connection, plugin, turn, SayersBack).Where(TurnFacts.IsOfPerson)];
        List<LoggedTurn> Shown(IEnumerable<LoggedTurn> to) =>
        [
            .. SqliteConversationStore.TurnsNamed(connection, plugin, [.. to.SelectMany(t => TurnFacts.ShownIn(t.Turn)).Distinct()])
                .Where(t => t.Turn.ConversationId.StartsWith(prefix, StringComparison.Ordinal)),
        ];
        var saying = before.Concat(Shown(before.Prepend(turn))).Where(t => missing.CodeIn(TurnFacts.TextOf(t.Turn))).ToList();
        foreach (var says in (Func<string, bool>[])[missing.WordsIn, missing.FigureIn])
        {
            var nearest = before.Find(t => says(TurnFacts.TextOf(t.Turn)));
            if (nearest is not null)
                saying.Add(nearest);
            if (Shown(nearest is null ? [turn] : [turn, nearest]).Find(t => says(TurnFacts.TextOf(t.Turn))) is { } source)
                saying.Add(source);
        }

        var asked = kind is null or MemorySource.Message;
        if (asked && missing.Bare && before.Count > 0)
            saying.Add(before[0]);
        return ([.. saying.DistinctBy(t => t.Id)], asked || saying.Count > 0);
    }

    private static string FirstLine(string text) => text.IndexOf('\n', StringComparison.Ordinal) is >= 0 and var end ? text[..end].Trim() : text.Trim();

    // Takes the excerpts of the turns out of what the conversations whose key begins with the prefix were shown.
    private static void CutShown(SqliteConnection connection, string plugin, string prefix, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return;
        var gone = ids as IReadOnlySet<long> ?? ids.ToHashSet();
        SqliteConversationStore.RewriteShown(
            connection, plugin, prefix, [PastQuotes.Quotation], text => PastQuotes.Without(text, gone),
            call => call.Name.Name != BaseTools.SearchConversations ? call : Without(call, gone));
    }

    // A result of the search without the excerpts of the turns.
    private static RecordedToolCall Without(RecordedToolCall call, IReadOnlySet<long> ids)
    {
        var text = PastQuotes.Without(call.Summary, ids);
        return text == call.Summary
            ? call
            : call with
            {
                Summary = text,
                Read = call.Read is { } read ? PastQuotes.Without(read, ids) : null,
            };
    }
}
