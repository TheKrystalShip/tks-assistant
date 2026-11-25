namespace TheKrystalShip.Agent.Contracts;

// The sync of two harnesses' stores: what a harness holds after a cursor, and the entries it lacks written to it.
// Every entry is named by a hash of its columns that is the same on every side, carries no person, and refers to
// another entry by that entry's hash. docs/harness-protocol.md is the prose.

/// <summary>The stores a sync call names, as the route's <c>{store}</c> segment spells them.</summary>
public static class SyncStores
{
    /// <summary>The plugin's conversations of the person, with the attachments their turns name.</summary>
    public const string Conversations = "conversations";

    /// <summary>The person's memory, whichever plugin wrote each line.</summary>
    public const string Memory = "memory";

    /// <summary>The person's profile: the base fields that are not device-only, and the plugin's own fields.</summary>
    public const string Profile = "profile";

    /// <summary>The person's saved approvals under the plugin.</summary>
    public const string Approvals = "approvals";

    /// <summary>Every store.</summary>
    public static IReadOnlyList<string> All { get; } = [Conversations, Memory, Profile, Approvals];
}

/// <summary>A conversation entry: the plugin's own conversation id and the stored columns, never the person.</summary>
public sealed record ConversationSyncEntry
{
    /// <summary>The entry's name: SHA-256 over its columns, the same on every side that holds it.</summary>
    public string Hash { get; set; } = "";

    /// <summary>The row the sender holds the entry at; the cursor of the page it is on.</summary>
    public long Row { get; set; }

    /// <summary>The plugin's id of the conversation, without the person's scope.</summary>
    public string Conversation { get; set; } = "";

    /// <summary>The entry's kind: <c>turn</c>, <c>started</c>, <c>step</c>, <c>result</c>, <c>checkpoint</c>, <c>moved</c>, <c>deleted</c> and the rest of the stored kinds.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The writer's clock, as stored: ISO 8601 in UTC with seven fractional digits.</summary>
    public string CreatedAt { get; set; } = "";

    /// <summary>The stored payload, with the person's scope and the row ids in it replaced by the id and the hash they name.</summary>
    public string Payload { get; set; } = "";

    /// <summary>The hash of the entry a checkpoint replays from; absent on every other entry.</summary>
    public string? ReplayFrom { get; set; }
}

/// <summary>An attachment a conversation's turn names, with its bytes.</summary>
public sealed record AttachmentSyncEntry
{
    /// <summary>SHA-256 over the plugin and the attachment's id.</summary>
    public string Hash { get; set; } = "";

    /// <summary>The plugin's id of the conversation that claimed it.</summary>
    public string Conversation { get; set; } = "";

    public string Id { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Name { get; set; } = "";

    public string MimeType { get; set; } = "";

    public long Size { get; set; }

    public string CreatedAt { get; set; } = "";

    /// <summary>The file's bytes, base64 in JSON.</summary>
    public byte[] Bytes { get; set; } = [];
}

/// <summary>A memory entry or a profile entry: a write or a clearing under a key, by whichever plugin made it.</summary>
public sealed record KeyedSyncEntry
{
    public string Hash { get; set; } = "";

    public long Row { get; set; }

    /// <summary>The plugin that wrote the entry; empty on a clearing.</summary>
    public string Plugin { get; set; } = "";

    /// <summary>The memory's key, or the profile field's store key (a base field's key, or <c>{plugin}.{key}</c> for a plugin's own).</summary>
    public string Key { get; set; } = "";

    /// <summary>A memory's <c>write</c> or <c>forgotten</c>; a profile field's <c>write</c> or <c>cleared</c>.</summary>
    public string Kind { get; set; } = "";

    public string CreatedAt { get; set; } = "";

    public string Payload { get; set; } = "";
}

/// <summary>An approval entry of the calling plugin: granted or removed.</summary>
public sealed record ApprovalSyncEntry
{
    public string Hash { get; set; } = "";

    public long Row { get; set; }

    public string Permission { get; set; } = "";

    public string Pattern { get; set; } = "";

    /// <summary><c>granted</c> or <c>removed</c>.</summary>
    public string Kind { get; set; } = "";

    public string Title { get; set; } = "";

    public string CreatedAt { get; set; } = "";
}

/// <summary>The answer to <c>GET /people/{subject}/sync/conversations</c>.</summary>
public sealed record ConversationSyncPage
{
    /// <summary>The entries after the cursor, oldest first; a reference points at an entry earlier in the order.</summary>
    public IReadOnlyList<ConversationSyncEntry> Entries { get; set; } = [];

    /// <summary>The attachments the entries' turns name.</summary>
    public IReadOnlyList<AttachmentSyncEntry> Attachments { get; set; } = [];

    /// <summary>The cursor to ask after for the next page: the last row the page scanned.</summary>
    public long Next { get; set; }

    /// <summary>Whether rows remain after <see cref="Next"/>.</summary>
    public bool More { get; set; }
}

/// <summary>The answer to <c>GET /people/{subject}/sync/memory</c> and <c>/sync/profile</c>.</summary>
public sealed record KeyedSyncPage
{
    public IReadOnlyList<KeyedSyncEntry> Entries { get; set; } = [];

    public long Next { get; set; }

    public bool More { get; set; }
}

/// <summary>The answer to <c>GET /people/{subject}/sync/approvals</c>.</summary>
public sealed record ApprovalSyncPage
{
    public IReadOnlyList<ApprovalSyncEntry> Entries { get; set; } = [];

    public long Next { get; set; }

    public bool More { get; set; }
}

/// <summary>The body of <c>POST /people/{subject}/sync/conversations</c>: entries in the order they were read, so a reference follows what it names.</summary>
public sealed record ConversationSyncPush
{
    public IReadOnlyList<ConversationSyncEntry> Entries { get; set; } = [];

    public IReadOnlyList<AttachmentSyncEntry> Attachments { get; set; } = [];
}

/// <summary>The body of <c>POST /people/{subject}/sync/memory</c> and <c>/sync/profile</c>.</summary>
public sealed record KeyedSyncPush
{
    public IReadOnlyList<KeyedSyncEntry> Entries { get; set; } = [];
}

/// <summary>The body of <c>POST /people/{subject}/sync/approvals</c>.</summary>
public sealed record ApprovalSyncPush
{
    public IReadOnlyList<ApprovalSyncEntry> Entries { get; set; } = [];
}

/// <summary>What a write did. Writing the same entries again adds none.</summary>
public sealed record SyncWriteResult
{
    /// <summary>Entries and attachments written.</summary>
    public int Added { get; set; }

    /// <summary>Entries and attachments already held, left as they are.</summary>
    public int Held { get; set; }

    /// <summary>Entries the sync does not carry: a device-only field, another plugin's own field.</summary>
    public int Rejected { get; set; }

    /// <summary>Hashes of entries whose reference to another entry is not held; written once the referenced entry is held.</summary>
    public IReadOnlyList<string> Missing { get; set; } = [];

    /// <summary>Hashes of entries whose columns do not hash to the name they came with.</summary>
    public IReadOnlyList<string> Invalid { get; set; } = [];
}
