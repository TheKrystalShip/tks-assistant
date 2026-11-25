using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The entries a harness's stores hold, read after a cursor and written where they are lacking, so two harnesses
/// on the same schema converge on the same entries. A store's entries are named by a hash of their columns
/// (<see cref="SyncConversationEntry.Hash"/>), never by their row ids, and an entry never changes once written, so
/// a write of an entry already held changes nothing.
/// <para>
/// Nothing here carries the person: a read answers the entries of one person's scope or subject, a write files
/// them under the person it is given. A conversation is read as the plugin's own id, and a reference to another
/// row travels as that row's hash.
/// </para>
/// </summary>
public interface ISyncStore
{
    /// <summary>
    /// Writes a <c>moved</c> entry naming <paramref name="home"/> on each of the person's conversations of
    /// <paramref name="plugin"/> that has none, so the side that reads them sends them as its own.
    /// </summary>
    Task StampAsync(string plugin, string scope, string home, CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversation entries of <paramref name="plugin"/> under <paramref name="scope"/> after row
    /// <paramref name="after"/>, oldest first, and the attachments they name, in a page of at most
    /// <paramref name="limit"/> entries.
    /// </summary>
    Task<SyncConversationPage> ReadConversationsAsync(
        string plugin, string scope, long after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Writes the entries not held, in the order given, so a reference resolves to an entry written before it.</summary>
    Task<SyncWritten> WriteConversationsAsync(
        string plugin, string scope, IReadOnlyList<SyncConversationEntry> entries, IReadOnlyList<SyncAttachment> attachments,
        CancellationToken cancellationToken = default);

    /// <summary>The person's memory entries after row <paramref name="after"/>, whichever plugin wrote them.</summary>
    Task<SyncKeyedPage> ReadMemoryAsync(string person, long after, int limit, CancellationToken cancellationToken = default);

    Task<SyncWritten> WriteMemoryAsync(string person, IReadOnlyList<SyncKeyedEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>
    /// The person's profile entries after row <paramref name="after"/> whose key <paramref name="admit"/> accepts.
    /// </summary>
    Task<SyncKeyedPage> ReadProfileAsync(
        string person, Func<string, bool> admit, long after, int limit, CancellationToken cancellationToken = default);

    Task<SyncWritten> WriteProfileAsync(
        string person, Func<string, bool> admit, IReadOnlyList<SyncKeyedEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>The person's approval entries under <paramref name="plugin"/> after row <paramref name="after"/>.</summary>
    Task<SyncApprovalPage> ReadApprovalsAsync(
        string plugin, string person, long after, int limit, CancellationToken cancellationToken = default);

    Task<SyncWritten> WriteApprovalsAsync(
        string plugin, string person, IReadOnlyList<SyncApprovalEntry> entries, CancellationToken cancellationToken = default);
}
