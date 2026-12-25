using Microsoft.Data.Sqlite;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The index the memory store keeps its entries searched in, written in the store's own transaction on its own
/// connection, so an entry and its place in the index commit or roll back together.
/// </summary>
public interface IMemoryIndex
{
    /// <summary>Holds the index's writer while the store's transaction runs; disposing it lets the writer go.</summary>
    IDisposable Hold();

    /// <summary>Readies a connection of the store's for the index's writes.</summary>
    void Prepare(SqliteConnection connection);

    /// <summary>
    /// Indexes <paramref name="memory"/>, <paramref name="person"/>'s, as it now stands, in place of what its key held;
    /// whether any text was erased.
    /// </summary>
    bool Write(SqliteConnection connection, SqliteTransaction transaction, string person, MemoryRecord memory);

    /// <summary>Takes <paramref name="agent"/>'s entry <paramref name="key"/> of <paramref name="person"/>'s out of the index.</summary>
    void Forget(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key);

    /// <summary>
    /// What <paramref name="agent"/>'s entry <paramref name="key"/> of <paramref name="person"/>'s said is not to be found any more where it was
    /// said: the entry was forgotten, or made private. Called before the entry's text is erased. <paramref name="origins"/> is where
    /// each write of the key came from, one for every write, whether it says where or not.
    /// </summary>
    void Left(
        SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key, IReadOnlyList<MemoryOrigin> origins);

    /// <summary>Carries what a committed erase overwrote out of the write-ahead log.</summary>
    void Checkpoint(SqliteConnection connection);
}

/// <summary>Where one write of an entry came from.</summary>
/// <param name="ConversationId">The conversation, by its key in the store; null for a write made by hand.</param>
/// <param name="Source">The message, answer or result there; null when none was recorded.</param>
public sealed record MemoryOrigin(string? ConversationId, MemorySource? Source);

/// <summary>The index of a store that keeps none: entries are kept and listed, and searched by nothing.</summary>
public sealed class NoMemoryIndex : IMemoryIndex
{
    /// <summary>The one instance.</summary>
    public static readonly NoMemoryIndex Instance = new();

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    public IDisposable Hold() => new Nothing();

    public void Prepare(SqliteConnection connection)
    {
    }

    public bool Write(SqliteConnection connection, SqliteTransaction transaction, string person, MemoryRecord memory) => false;

    public void Forget(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key)
    {
    }

    public void Left(
        SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key, IReadOnlyList<MemoryOrigin> origins)
    {
    }

    public void Checkpoint(SqliteConnection connection)
    {
    }
}
