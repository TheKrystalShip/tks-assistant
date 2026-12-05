using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// An <see cref="IMemoryStore"/> held in a dictionary: the durable store's resolved behaviour without a
/// database file. Its append-only shape is not modelled, because nothing above the store can observe it:
/// a caller sees only what stands, which is what the tests here assert on. Memory is per agent, so a line
/// is filed under the person, the agent that wrote it and its key. The synchronous reads
/// (<see cref="Get"/>, <see cref="List"/>, <see cref="Count"/>) are the same answers without an
/// <c>await</c>, for a test that only looks.
/// </summary>
internal sealed class InMemoryMemoryStore : IMemoryStore
{
    private readonly Dictionary<(string Person, string Agent), Dictionary<string, MemoryRecord>> _held = [];

    private Dictionary<string, MemoryRecord> Held(string person, string agent) =>
        _held.TryGetValue((person, agent), out var owned) ? owned : _held[(person, agent)] = [];

    public IReadOnlyList<MemoryRecord> List(string person, string agent) =>
        string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent)
            ? []
            : [.. Held(person, agent).Values.OrderByDescending(m => m.WrittenAt).ThenBy(m => m.Key)];

    public MemoryRecord? Get(string person, string agent, string key) =>
        string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(key)
            ? null
            : Held(person, agent).GetValueOrDefault(key);

    public int Count(string person, string agent) =>
        string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) ? 0 : Held(person, agent).Count;

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Task.FromResult(List(person, agent));

    public Task<MemoryRecord?> GetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(Get(person, agent, key));

    public Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(memory.Key) || string.IsNullOrEmpty(memory.Plugin))
            return Task.FromResult(false);

        Held(person, memory.Plugin)[memory.Key] = memory;
        return Task.FromResult(true);
    }

    public Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(!string.IsNullOrEmpty(person) && !string.IsNullOrEmpty(agent) && !string.IsNullOrEmpty(key) && Held(person, agent).Remove(key));

    /// <summary>Entries whose summary or body holds any word of the query, as the start of a word, case aside.</summary>
    public Task<IReadOnlyList<MemoryMatch>> SearchAsync(
        string person, string agent, string query, int limit, CancellationToken cancellationToken = default)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        IReadOnlyList<MemoryMatch> found = [.. List(person, agent)
            .Where(m => words.Any(w => Holds(m.Summary, w) || Holds(m.Body, w)))
            .Take(limit)
            .Select(m => new MemoryMatch(m, Holds(m.Summary, words[0]) ? m.Summary : m.Body))];
        return Task.FromResult(found);
    }

    private static bool Holds(string text, string word) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(t => t.StartsWith(word, StringComparison.OrdinalIgnoreCase));

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Task.FromResult(Count(person, agent));

    public Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<(string Person, string Agent)>>([.. _held.Keys]);

    private readonly Dictionary<(string Person, string Agent, string Key, string File), byte[]> _files = [];

    public async Task<bool> WriteWithFilesAsync(
        string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken = default)
    {
        if (!await WriteAsync(person, memory, cancellationToken))
            return false;
        foreach (var (id, bytes) in files)
            _files[(person, memory.Plugin, memory.Key, id)] = bytes;
        return true;
    }

    public Task<byte[]?> ReadFileAsync(string person, string agent, string key, string fileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_files.GetValueOrDefault((person, agent, key, fileId)));

    private readonly Dictionary<(string Person, string Agent, string Key, string Model), MemoryVector> _vectors = [];

    public Task<IReadOnlyList<MemoryVector>> VectorsAsync(string person, string agent, string model, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<MemoryVector> held = [.. _vectors
            .Where(v => v.Key.Person == person && v.Key.Agent == agent && v.Key.Model == model && Get(person, agent, v.Key.Key) is not null)
            .Select(v => v.Value)];
        return Task.FromResult(held);
    }

    public Task<bool> SetVectorAsync(string person, string agent, MemoryVector vector, CancellationToken cancellationToken = default)
    {
        if (Get(person, agent, vector.Key) is null)
            return Task.FromResult(false);
        _vectors[(person, agent, vector.Key, vector.Model)] = vector;
        return Task.FromResult(true);
    }
}
