using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The name of an entry on every side that holds it: a SHA-256 over the columns that make the entry, in a fixed
/// order and a fixed encoding, leaving out the local row id and the person.
/// </summary>
/// <remarks>
/// <para>
/// The encoding is the store's tag followed by the entry's columns, each as a 4-byte big-endian length and the
/// column's UTF-8 bytes; an absent column is the length <c>0xFFFFFFFF</c> with no bytes. The hash is the digest as
/// 64 lowercase hex characters. Text columns are hashed as stored, so two sides hash the same entry to the same
/// name whenever they hold the same text.
/// </para>
/// <para>
/// A column that refers to another row (a conversation entry's replay point, a verdict's turn, a branch's cut)
/// is hashed as the hash of the row it names, so the name does not depend on either side's row ids.
/// </para>
/// </remarks>
internal static class SyncHash
{
    public const string ConversationTag = "conversation";
    public const string MemoryTag = "memory";
    public const string ProfileTag = "profile";
    public const string ApprovalTag = "approval";
    public const string AttachmentTag = "attachment";

    /// <summary>A conversation entry: <paramref name="conversationId"/> is the plugin's id, without the person's scope.</summary>
    public static string Conversation(
        string plugin, string conversationId, string kind, string createdAt, string payload, string? replayFromHash) =>
        Of(ConversationTag, plugin, conversationId, kind, createdAt, payload, replayFromHash);

    public static string Memory(string plugin, string key, string kind, string createdAt, string payload) =>
        Of(MemoryTag, plugin, key, kind, createdAt, payload);

    public static string Profile(string plugin, string section, string key, string kind, string createdAt, string payload) =>
        Of(ProfileTag, plugin, section, key, kind, createdAt, payload);

    public static string Approval(string plugin, string permission, string pattern, string kind, string createdAt) =>
        Of(ApprovalTag, plugin, permission, pattern, kind, createdAt);

    public static string Attachment(string plugin, string id) => Of(AttachmentTag, plugin, id);

    /// <summary>The hash of a tag and its columns in the encoding above.</summary>
    public static string Of(params string?[] columns)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var column in columns)
        {
            if (column is null)
            {
                BinaryPrimitives.WriteUInt32BigEndian(length, uint.MaxValue);
                hash.AppendData(length);
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(column);
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
