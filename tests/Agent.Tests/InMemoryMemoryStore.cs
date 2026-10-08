using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// An <see cref="IMemoryStore"/> held in a dictionary — the durable store's resolved behaviour without a
/// database file. Its append-only shape is not modelled, because nothing above the store can observe it:
/// a caller sees only what stands, which is what the tests here assert on. The synchronous reads
/// (<see cref="Get"/>, <see cref="List"/>, <see cref="Count"/>) are the same answers without an
/// <c>await</c>, for a test that only looks.
/// </summary>
internal sealed class InMemoryMemoryStore(int maxPerPerson = 64) : IMemoryStore
{
    private readonly Dictionary<string, Dictionary<string, MemoryRecord>> _byPerson = [];

    private Dictionary<string, MemoryRecord> Person(string person) =>
        _byPerson.TryGetValue(person, out var owned) ? owned : _byPerson[person] = [];

    public IReadOnlyList<MemoryRecord> List(string person) =>
        string.IsNullOrEmpty(person)
            ? []
            : [.. Person(person).Values.OrderByDescending(m => m.WrittenAt).ThenBy(m => m.Key)];

    public MemoryRecord? Get(string person, string key) =>
        string.IsNullOrEmpty(person) || string.IsNullOrEmpty(key)
            ? null
            : Person(person).GetValueOrDefault(key);

    public int Count(string person) => string.IsNullOrEmpty(person) ? 0 : Person(person).Count;

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, CancellationToken cancellationToken = default) =>
        Task.FromResult(List(person));

    public Task<MemoryRecord?> GetAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(Get(person, key));

    public Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(memory.Key))
            return Task.FromResult(false);

        var owned = Person(person);
        if (!owned.ContainsKey(memory.Key) && owned.Count >= maxPerPerson)
            return Task.FromResult(false);

        owned[memory.Key] = memory;
        return Task.FromResult(true);
    }

    public Task<bool> ForgetAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(!string.IsNullOrEmpty(person) && !string.IsNullOrEmpty(key) && Person(person).Remove(key));

    public Task<int> CountAsync(string person, CancellationToken cancellationToken = default) =>
        Task.FromResult(Count(person));
}
