namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A conversation entry as the sync carries it: subject-free, with the plugin's own conversation id, text columns as
/// stored, and a reference to another row as that row's hash.
/// </summary>
/// <param name="Hash">The entry's name (<c>SyncHash</c>), the same on every side.</param>
/// <param name="Row">The holder's row id; the cursor of the page it is on.</param>
/// <param name="Conversation">The plugin's id of the conversation, without the person's scope.</param>
/// <param name="Kind">The entry's kind, as stored.</param>
/// <param name="CreatedAt">The writer's clock, as stored.</param>
/// <param name="Payload">The stored payload; the person's scope and row ids in it are replaced by the id and the hash they name.</param>
/// <param name="ReplayFrom">The hash of the entry a checkpoint replays from.</param>
public sealed record SyncConversationEntry(
    string Hash, long Row, string Conversation, string Kind, string CreatedAt, string Payload, string? ReplayFrom);

/// <summary>An attachment a conversation claimed, with its bytes.</summary>
public sealed record SyncAttachment(
    string Hash, string Conversation, string Id, string Kind, string Name, string MimeType, long Size, string CreatedAt, byte[] Bytes);

/// <summary>A memory entry or a profile entry: written or cleared under a key, by whichever plugin.</summary>
public sealed record SyncKeyedEntry(string Hash, long Row, string Plugin, string Key, string Kind, string CreatedAt, string Payload);

/// <summary>An approval entry of the calling plugin.</summary>
public sealed record SyncApprovalEntry(
    string Hash, long Row, string Permission, string Pattern, string Kind, string Title, string CreatedAt);

/// <summary>A page of conversation entries, with the attachments they name.</summary>
/// <param name="Entries">The entries, oldest row first.</param>
/// <param name="Attachments">The attachments the entries name, with their bytes.</param>
/// <param name="Next">The row to ask after for the next page: the last row the page scanned.</param>
/// <param name="More">Whether rows remain after <paramref name="Next"/>.</param>
public sealed record SyncConversationPage(
    IReadOnlyList<SyncConversationEntry> Entries, IReadOnlyList<SyncAttachment> Attachments, long Next, bool More);

/// <summary>A page of memory or profile entries.</summary>
public sealed record SyncKeyedPage(IReadOnlyList<SyncKeyedEntry> Entries, long Next, bool More);

/// <summary>A page of approval entries.</summary>
public sealed record SyncApprovalPage(IReadOnlyList<SyncApprovalEntry> Entries, long Next, bool More);

/// <summary>What a write of entries did.</summary>
/// <param name="Added">Entries and attachments written.</param>
/// <param name="Held">Entries and attachments already held, left as they are.</param>
/// <param name="Rejected">Entries the sync does not carry (a field that stays on the device, another plugin's field): not written.</param>
/// <param name="Missing">Hashes of entries whose reference to another entry is not held: not written; sent again once the referenced entry is held.</param>
/// <param name="Invalid">Hashes of entries whose columns do not hash to the name they came with: not written.</param>
public sealed record SyncWritten(
    int Added, int Held, int Rejected, IReadOnlyList<string> Missing, IReadOnlyList<string> Invalid);
