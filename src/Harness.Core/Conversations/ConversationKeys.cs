namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// How a person's conversation is filed in the store. A plugin names a conversation with its own id;
/// the store keys it by the plugin and the key made here, which puts the person in front of the id.
/// </summary>
/// <remarks>
/// <para>
/// <b>A conversation belongs to a person.</b> Two people of one plugin who use the same conversation id
/// have two conversations, and a person can list only the keys that begin with their own scope. The
/// subject is percent-encoded so it holds no <c>:</c>, which makes <c>&lt;scope&gt;:</c> a prefix that
/// no other subject's keys share.
/// </para>
/// </remarks>
internal static class ConversationKeys
{
    private const char Separator = ':';

    /// <summary>The prefix of every conversation key of <paramref name="subject"/>, without the separator.</summary>
    public static string ScopeOf(string subject) => Uri.EscapeDataString(subject);

    /// <summary>The prefix every conversation key of <paramref name="subject"/> starts with, separator included.</summary>
    public static string PrefixOf(string subject) => ScopeOf(subject) + Separator;

    /// <summary>The first key after every conversation key of <paramref name="subject"/>, in the store's order.</summary>
    public static string PastPrefixOf(string subject) => ScopeOf(subject) + (char)(Separator + 1);

    /// <summary>The store key of <paramref name="conversationId"/> for <paramref name="subject"/>.</summary>
    public static string Of(string subject, string conversationId) =>
        ScopeOf(subject) + Separator + conversationId;

    /// <summary>The subject a stored key is scoped to, and the plugin's id within it; null for a key that names none.</summary>
    public static (string Subject, string ConversationId)? Split(string key)
    {
        var at = key.IndexOf(Separator, StringComparison.Ordinal);
        return at > 0 ? (Uri.UnescapeDataString(key[..at]), key[(at + 1)..]) : null;
    }

    /// <summary>The plugin's id for a stored key of <paramref name="subject"/>; the key itself when it is not one of theirs.</summary>
    public static string IdOf(string subject, string key)
    {
        var prefix = ScopeOf(subject) + Separator;
        return key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] : key;
    }
}
