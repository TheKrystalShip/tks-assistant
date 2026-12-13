using Microsoft.Data.Sqlite;

using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory's index in tks-embedding's engine: each entry is a host item, written in the memory store's own
/// transaction. A person's entry is a memory entry owned by the person and the agent; the agent's knowledge is a
/// knowledge section owned by <see cref="MemoryOwners.Knowledge"/> and the agent, under its subject. A private entry is
/// indexed by its summary alone, and a draft of the knowledge is kept but never searched or embedded.
/// </summary>
public sealed class MemoryIndex(EmbeddingEngine engine) : IMemoryIndex
{
    private sealed class Held(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public IDisposable Hold()
    {
        engine.WriteLock.Wait();
        return new Held(engine.WriteLock);
    }

    public void Prepare(SqliteConnection connection) => engine.PrepareConnection(connection);

    public bool Write(SqliteConnection connection, SqliteTransaction transaction, string person, MemoryRecord memory) =>
        engine.WriteItem(connection, transaction, Item(person, memory));

    public void Forget(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key) =>
        engine.ForgetItem(connection, transaction, Kind(person), new ItemOwner(person, agent), key);

    public void Checkpoint(SqliteConnection connection) => EmbeddingEngine.Checkpoint(connection);

    /// <summary>The kind of item <paramref name="person"/>'s entries are.</summary>
    internal static string Kind(string person) =>
        person == MemoryOwners.Knowledge ? ItemKinds.KnowledgeSection : ItemKinds.MemoryEntry;

    /// <summary><paramref name="memory"/>, <paramref name="person"/>'s, as the engine indexes it.</summary>
    internal static HostItem Item(string person, MemoryRecord memory) =>
        new(Kind(person), new ItemOwner(person, memory.Plugin), memory.Key, memory.Summary, memory.Private ? "" : memory.Body)
        {
            Private = memory.Private,
            Draft = memory.Knowledge is { Draft: true },
            Subject = memory.Knowledge?.Subject ?? "",
        };
}
