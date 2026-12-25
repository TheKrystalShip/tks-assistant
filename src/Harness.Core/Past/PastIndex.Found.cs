using Microsoft.Data.Sqlite;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

// What may be found, asked of the log at the moment it is read.
internal sealed partial class PastIndex
{
    // How many turns on each side of one a reading around it can show.
    private const int Neighbours = 20;

    /// <summary>
    /// The turns of <paramref name="ids"/> that may be found now, as the log holds them: the person's own with the agent, shown by a
    /// conversation that is not deleted, and not kept out; none once they switched the search off. The engine may hold a turn for a moment
    /// longer, so whatever a search answers goes through here.
    /// </summary>
    public IReadOnlyList<SaidTurn> Standing(string plugin, string subject, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
            return [];
        using var connection = Open();
        return !Searched(connection, plugin, subject)
            ? []
            : [.. SqliteConversationStore.TurnsNamed(connection, plugin, ids).Where(t => MayBeFound(connection, plugin, subject, t)).Select(SaidOf)];
    }

    /// <summary>
    /// The turn <paramref name="id"/> and those next to it in its conversation that may be found, oldest first; none when that turn itself
    /// may not be.
    /// </summary>
    public IReadOnlyList<SaidTurn> Around(string plugin, string subject, long id)
    {
        using var connection = Open();
        if (!Searched(connection, plugin, subject) || SqliteConversationStore.TurnsNamed(connection, plugin, [id]) is not [var turn]
            || !MayBeFound(connection, plugin, subject, turn))
            return [];
        var conversation = turn.Turn.ConversationId;
        // What a branch inherits belongs to the conversation it was made from.
        return
        [
            .. SqliteConversationStore.TurnsBefore(connection, plugin, turn, Neighbours).Where(t => t.Turn.ConversationId == conversation).Reverse()
                .Append(turn).Concat(SqliteConversationStore.TurnsAfter(connection, plugin, conversation, id, Neighbours))
                .Where(t => MayBeFound(connection, plugin, subject, t)).Select(SaidOf),
        ];
    }

    private static bool MayBeFound(SqliteConnection connection, string plugin, string subject, LoggedTurn turn) =>
        turn.Turn.ConversationId is var conversation && conversation.StartsWith(ConversationKeys.PrefixOf(subject), StringComparison.Ordinal)
        && TurnFacts.IsOfPerson(turn) && !IsOut(connection, plugin, turn.Id)
        && !SqliteConversationStore.IsDeleted(connection, plugin, conversation)
        && !SqliteConversationStore.IsTakenBack(connection, plugin, conversation, turn.Id)
        && !SqliteConversationStore.IsSuperseded(connection, plugin, turn.Turn)
        && !SqliteConversationStore.IsSubagentOf(connection, plugin, conversation);

    private static SaidTurn SaidOf(LoggedTurn turn) =>
        new(turn.Id, turn.Turn.ConversationId, turn.Turn.StartedAt, TurnFacts.SaidIn(turn.Turn), turn.Turn.Final?.Trim() ?? "");

    /// <summary>
    /// The past turns a turn was recorded with, as a surface shows them: their conversations as they stand now. One of a deleted conversation
    /// is named as that; one its conversation shows no more names the conversation alone; one that is not to be found any more is left out. A
    /// conversation whose title came from a turn that is not to be found has none.
    /// </summary>
    public IReadOnlyList<PastTurn> Shown(string plugin, string subject, IReadOnlyList<PastTurnRecord>? found)
    {
        if (found is not { Count: > 0 })
            return [];
        using var connection = Open();
        var searched = Searched(connection, plugin, subject);
        var shown = new List<PastTurn>();
        foreach (var past in found)
        {
            var held = SqliteConversationStore.TurnsNamed(connection, plugin, [past.RecordId]).SingleOrDefault();
            var deleted = SqliteConversationStore.IsDeleted(connection, plugin, past.ConversationId);
            if (held is not null && IsOut(connection, plugin, held.Id))
                continue;
            var takenBack = held is not null && SqliteConversationStore.IsTakenBack(connection, plugin, past.ConversationId, held.Id);
            var said = held is null || deleted || takenBack || !searched ? null
                : TurnFacts.SaidIn(held.Turn) is { Length: > 0 } words ? words : held.Turn.Final?.Trim();
            var named = held is not null
                && (SqliteConversationStore.FirstAsked(connection, plugin, past.ConversationId) is not { } first || !IsOut(connection, plugin, first.Id));
            shown.Add(new PastTurn
            {
                ConversationId = ConversationKeys.IdOf(subject, past.ConversationId),
                RecordId = takenBack ? null : past.RecordId,
                Title = named ? SqliteConversationStore.TitleIn(connection, plugin, past.ConversationId) : "",
                At = past.At,
                Said = said is { Length: > 0 } ? ConversationTitle.Shorten(said) : null,
                Deleted = deleted ? true : null,
            });
        }

        return shown;
    }
}
