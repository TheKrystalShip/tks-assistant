using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory store as the harness uses it: forgetting an entry also rewrites the <c>recall</c> results that showed it,
/// in every conversation of the person's under the agent, so what a person asks to be forgotten leaves the
/// conversations that read it as well as the memory. The conversations stay; a result that showed the entry reads
/// <see cref="Redacted"/>.
/// </summary>
internal sealed class ForgettingMemoryStore(IMemoryStore inner, IConversationStore conversations) : IMemoryStore
{
    /// <summary>What a <c>recall</c> result that showed a forgotten entry reads.</summary>
    public const string Redacted = "A memory entry stood here; the person has since had it forgotten.";

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        inner.ListAsync(person, agent, cancellationToken);

    public Task<MemoryRecord?> GetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        inner.GetAsync(person, agent, key, cancellationToken);

    public Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(person, memory, cancellationToken);

    public Task<bool> WriteWithFilesAsync(
        string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken = default) =>
        inner.WriteWithFilesAsync(person, memory, files, cancellationToken);

    public Task<byte[]?> ReadFileAsync(string person, string agent, string key, string fileId, CancellationToken cancellationToken = default) =>
        inner.ReadFileAsync(person, agent, key, fileId, cancellationToken);

    public async Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default)
    {
        if (!await inner.ForgetAsync(person, agent, key, cancellationToken))
            return false;

        // Every recall result names each entry it shows by its key, so the key's line marks the results to rewrite.
        await conversations.RedactResultsAsync(
            agent, ConversationKeys.PrefixOf(person), BaseTools.Recall,
            RecallTool.KeyMark(key), Redacted, cancellationToken);
        return true;
    }

    public Task<IReadOnlyList<MemoryMatch>> SearchAsync(
        string person, string agent, string query, int limit, CancellationToken cancellationToken = default) =>
        inner.SearchAsync(person, agent, query, limit, cancellationToken);

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        inner.CountAsync(person, agent, cancellationToken);
}
