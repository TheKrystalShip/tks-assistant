using Microsoft.Data.Sqlite;

using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory's index in tks-embedding's engine: each entry is a host item, written in the memory store's own
/// transaction. A person's entry is a memory entry owned by the person and the agent. A private entry is indexed by its
/// summary alone. The agent's drafts of knowledge (<see cref="MemoryOwners.Knowledge"/>) are kept but never indexed: what
/// the agent knows is the documents of its collections. What an entry said leaves what the conversations were shown of it and
/// the search of them (<see cref="PastIndex"/>) with it, and a reminder of it that was not told is settled.
/// </summary>
internal sealed class MemoryIndex(EmbeddingEngine engine, PastIndex past, NoticeStore notices, TimeProvider clock) : IMemoryIndex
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
        !MemoryOwners.IsKnowledge(person) && engine.WriteItem(connection, transaction, Item(person, memory));

    public void Forget(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key)
    {
        engine.ForgetItem(connection, transaction, Kind(person), new ItemOwner(person, agent), key);
        notices.SettleReminders(connection, agent, person, key, clock.GetUtcNow());
    }

    public void Left(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, MemoryLeft entry)
    {
        if (!MemoryOwners.IsKnowledge(person))
            past.EntryLeft(connection, transaction, agent, person, entry);
    }

    public IReadOnlyList<ReviewedMemory> ForgetTidied(string person, string agent, string words) => past.ForgetTidied(agent, person, words);

    public void Checkpoint(SqliteConnection connection) => EmbeddingEngine.Checkpoint(connection);

    /// <summary>The kind of item <paramref name="person"/>'s entries are.</summary>
    internal static string Kind(string person) =>
        person == MemoryOwners.Knowledge ? ItemKinds.KnowledgeSection : ItemKinds.MemoryEntry;

    /// <summary><paramref name="memory"/>, <paramref name="person"/>'s, as the engine indexes it.</summary>
    internal static HostItem Item(string person, MemoryRecord memory) =>
        new(Kind(person), new ItemOwner(person, memory.Plugin), memory.Key, memory.Summary, memory.Private ? "" : memory.Body)
        {
            Private = memory.Private,
        };
}
