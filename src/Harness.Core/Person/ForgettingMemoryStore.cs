using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory store as the harness uses it: forgetting an entry also rewrites the <c>recall</c> results that showed it,
/// in every conversation of the person's under the agent, so what a person asks to be forgotten leaves the
/// conversations that read it as well as the memory. The conversations stay; a result that showed the entry reads
/// <see cref="Redacted"/>, or <see cref="Tidied"/> where nobody asked, and a reminder of the entry not yet told is settled. Making an entry private rewrites the results that showed it in clear the same way, to
/// <see cref="Sealed"/>; a result that showed it after, opened by the person, stays as it is.
/// </summary>
internal sealed class ForgettingMemoryStore(IMemoryStore inner, IConversationStore conversations, NoticeBook notices) : IMemoryStore
{
    /// <summary>What a <c>recall</c> result that showed a forgotten entry reads.</summary>
    public const string Redacted = "A memory entry stood here; the person has since had it forgotten.";

    /// <summary>What a <c>recall</c> result that showed an entry reads once the entry was taken out with nobody asking.</summary>
    public const string Tidied = "A memory entry stood here; it no longer held and is gone from the memory.";

    /// <summary>What a <c>recall</c> result that showed an entry in clear reads once the entry is made private.</summary>
    public const string Sealed = "A memory entry stood here; the person has since made it private.";

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        inner.ListAsync(person, agent, cancellationToken);

    public Task<MemoryRecord?> GetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        inner.GetAsync(person, agent, key, cancellationToken);

    public async Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        var sealing = await SealsAsync(person, memory, cancellationToken);
        var written = await inner.WriteAsync(person, memory, cancellationToken);
        if (written && sealing)
            await RedactAsync(person, memory.Plugin, memory.Key, Sealed, cancellationToken);
        return written;
    }

    public async Task<bool> WriteWithFilesAsync(
        string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken = default)
    {
        var sealing = await SealsAsync(person, memory, cancellationToken);
        var written = await inner.WriteWithFilesAsync(person, memory, files, cancellationToken);
        if (written && sealing)
            await RedactAsync(person, memory.Plugin, memory.Key, Sealed, cancellationToken);
        return written;
    }

    // Whether the write makes private an entry that stood in clear.
    private async Task<bool> SealsAsync(string person, MemoryRecord memory, CancellationToken cancellationToken) =>
        memory.Private && await inner.GetAsync(person, memory.Plugin, memory.Key, cancellationToken) is { Private: false };

    public Task<byte[]?> ReadFileAsync(string person, string agent, string key, string fileId, CancellationToken cancellationToken = default) =>
        inner.ReadFileAsync(person, agent, key, fileId, cancellationToken);

    public async Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        await inner.ForgetAsync(person, agent, key, cancellationToken) && await GoneAsync(person, agent, key, Redacted, cancellationToken);

    public async Task<bool> TidyAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        await inner.TidyAsync(person, agent, key, cancellationToken) && await GoneAsync(person, agent, key, Tidied, cancellationToken);

    private async Task<bool> GoneAsync(string person, string agent, string key, string text, CancellationToken cancellationToken)
    {
        await RedactAsync(person, agent, key, text, cancellationToken);
        notices.SettleReminders(agent, person, key);
        return true;
    }

    // Every recall result names each entry it shows by its key, so the key's line marks the results to rewrite.
    private Task RedactAsync(string person, string agent, string key, string text, CancellationToken cancellationToken) =>
        conversations.RedactResultsAsync(
            agent, ConversationKeys.PrefixOf(person), BaseTools.Recall, RecallTool.KeyMark(key), text, cancellationToken);

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        inner.CountAsync(person, agent, cancellationToken);

    public Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default) =>
        inner.OwnersAsync(cancellationToken);
}
