using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The memory store as the harness uses it: forgetting an entry also takes it out of what was shown of it, in every conversation of the
/// person's under the agent, so what a person asks to be forgotten leaves the conversations that read it as well as the memory. The
/// conversations stay; a <c>recall</c> result that showed the entry reads <see cref="Redacted"/>, one that stood beside a message leaves
/// it without a word, and a reminder of the entry not yet told is settled. An entry taken out with nobody asking stays in what showed it,
/// as what was read on its day. Making an entry private takes out what was shown of it in clear as forgetting does, the results reading
/// <see cref="Sealed"/>; a result that showed it after, opened by the person, stays as it is.
/// </summary>
internal sealed class ForgettingMemoryStore(IMemoryStore inner, IConversationStore conversations, NoticeBook notices, PastIndex past) : IMemoryStore
{
    /// <summary>What a <c>recall</c> result that showed a forgotten entry reads.</summary>
    public const string Redacted = "A memory entry stood here; the person has since had it forgotten.";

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

    public async Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default)
    {
        if (!await inner.ForgetAsync(person, agent, key, cancellationToken))
            return false;
        await RedactAsync(person, agent, key, Redacted, cancellationToken);
        notices.SettleReminders(agent, person, key);
        return true;
    }

    public async Task<bool> TidyAsync(string person, string agent, string key, CancellationToken cancellationToken = default)
    {
        if (!await inner.TidyAsync(person, agent, key, cancellationToken))
            return false;
        notices.SettleReminders(agent, person, key);
        return true;
    }

    public Task<IReadOnlyList<ReviewedMemory>> ForgetTidiedAsync(string person, string agent, string words, CancellationToken cancellationToken = default) =>
        Task.FromResult(past.ForgetTidied(agent, person, words));

    private Task RedactAsync(string person, string agent, string key, string text, CancellationToken cancellationToken) =>
        LeaveOutAsync(conversations, person, agent, key, text, cancellationToken);

    /// <summary>
    /// Takes out of the conversations those of <paramref name="keys"/> that were forgotten, or made private, after <paramref name="since"/>.
    /// </summary>
    public static async Task LeaveOutAsync(
        IMemoryStore memories, IConversationStore conversations, string person, string agent, IReadOnlyList<string> keys, DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            var entry = await memories.GetAsync(person, agent, key, cancellationToken);
            if (entry is null || entry.Private && entry.WrittenAt >= since)
                await LeaveOutAsync(conversations, person, agent, key, entry is null ? Redacted : Sealed, cancellationToken);
        }
    }

    // A recall result, and what stands beside a message, name each entry they show by its key. The result says that an entry stood in it;
    // beside a message, where nobody asked for one, it leaves without a word.
    private static Task LeaveOutAsync(
        IConversationStore conversations, string person, string agent, string key, string text, CancellationToken cancellationToken)
    {
        var mark = RecallTool.KeyMark(key);
        return conversations.RewriteShownAsync(
            agent, ConversationKeys.PrefixOf(person), mark, beside => MemoryMatches.Without(beside, key),
            call => call.Name.Name == BaseTools.Recall
                && (call.Summary.Contains(mark, StringComparison.Ordinal) || call.Read?.Contains(mark, StringComparison.Ordinal) == true)
                ? call with { Summary = text, Read = null }
                : call,
            cancellationToken);
    }

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        inner.CountAsync(person, agent, cancellationToken);

    public Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default) =>
        inner.OwnersAsync(cancellationToken);
}
