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
    /// What an entry of <paramref name="person"/>'s with <paramref name="agent"/> said is not to be read or found any more where it was said and
    /// shown: the entry was forgotten, or made private. Called before its text is erased, in the same transaction.
    /// </summary>
    void Left(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, MemoryLeft entry);

    /// <summary>
    /// Forgets the entries that were taken out with nobody asking and held <paramref name="words"/>, in a transaction of its own
    /// (<see cref="IMemoryStore.ForgetTidiedAsync"/>); answers the lines it knew.
    /// </summary>
    IReadOnlyList<ReviewedMemory> ForgetTidied(string person, string agent, string words);

    /// <summary>Carries what a committed erase overwrote out of the write-ahead log.</summary>
    void Checkpoint(SqliteConnection connection);
}

/// <summary>Where one write of an entry came from.</summary>
/// <param name="ConversationId">The conversation, by its key in the store; null for a write made by hand.</param>
/// <param name="Source">The message, answer or result there; null when none was recorded.</param>
public sealed record MemoryOrigin(string? ConversationId, MemorySource? Source);

/// <summary>One write of an entry that has not been erased.</summary>
/// <param name="Origin">Where it came from.</param>
/// <param name="Text">Its line and its text; the line alone for a private one.</param>
/// <param name="Private">Whether its text was sealed.</param>
public sealed record MemoryWritten(MemoryOrigin Origin, string Text, bool Private);

/// <summary>An entry that was forgotten, or made private.</summary>
/// <param name="Key">Its key.</param>
/// <param name="Writes">What it was written with, the first write first; the one that makes it private is not among them.</param>
/// <param name="Forgotten">Whether it was forgotten; false when it was made private.</param>
public sealed record MemoryLeft(string Key, IReadOnlyList<MemoryWritten> Writes, bool Forgotten)
{
    /// <summary>Where it was asked for; null when the act names no place.</summary>
    public MemoryOrigin? Asked { get; init; }
}

/// <summary>An entry whose text is not to be read any more.</summary>
/// <param name="Key">Its key.</param>
/// <param name="At">When it was last forgotten or made private.</param>
/// <param name="Forgotten">Whether it was forgotten; false when it stands and is private.</param>
public sealed record MemoryTaken(string Key, DateTimeOffset At, bool Forgotten);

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

    public IReadOnlyList<ReviewedMemory> ForgetTidied(string person, string agent, string words) => [];

    public void Left(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, MemoryLeft entry)
    {
    }

    public void Checkpoint(SqliteConnection connection)
    {
    }
}
