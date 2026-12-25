using Microsoft.Data.Sqlite;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// An index of what was said that the conversation store keeps in step with its log: each call runs in the store's own
/// transaction on its own connection, so a turn and its place in the index, or a conversation's end and the index's, commit or
/// roll back together.
/// </summary>
public interface ITurnIndex
{
    /// <summary>Holds the index's writer while the store's transaction runs; disposing it lets the writer go.</summary>
    IDisposable Hold();

    /// <summary>Readies a connection of the store's for the index's writes.</summary>
    void Prepare(SqliteConnection connection);

    /// <summary>
    /// A turn ended and was recorded under <paramref name="recordId"/>. It never throws: a turn is not lost over its place in an index.
    /// </summary>
    void Recorded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long recordId);

    /// <summary>The conversation was taken back to <paramref name="throughRecordId"/>: what it no longer shows leaves the index.</summary>
    void Rewound(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long throughRecordId);

    /// <summary>The message was said again in a longer one that took its place: its turn leaves the index.</summary>
    void Superseded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, string messageId);

    /// <summary>The conversation was deleted: everything of it leaves the index, whether its log stays or not.</summary>
    void Deleted(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId);

    /// <summary>Everything the person said to the agent is erased, and leaves the index.</summary>
    void Erased(SqliteConnection connection, SqliteTransaction transaction, string plugin, string person);
}
