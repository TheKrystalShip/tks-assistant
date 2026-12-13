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

    /// <summary>Carries what a committed erase overwrote out of the write-ahead log.</summary>
    void Checkpoint(SqliteConnection connection);
}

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

    public void Checkpoint(SqliteConnection connection)
    {
    }
}
