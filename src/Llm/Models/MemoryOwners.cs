namespace TheKrystalShip.Llm.Models;

/// <summary>The reserved owners of memory that no person is.</summary>
public static class MemoryOwners
{
    /// <summary>
    /// The owner of an agent's knowledge: the reference notes every person's conversations with the agent read. It is no
    /// person, so nothing that lists, notifies or reads people's memory visits it.
    /// </summary>
    public const string Knowledge = "@knowledge";

    /// <summary>The text every knowledge key starts with.</summary>
    public const string KnowledgeKeyPrefix = "kn-";

    /// <summary>Whether <paramref name="person"/> is the owner of an agent's knowledge.</summary>
    public static bool IsKnowledge(string? person) => string.Equals(person, Knowledge, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="key"/> is filed in an agent's knowledge: <c>kn-</c> and then letters, digits and hyphens.</summary>
    public static bool IsKnowledgeKey(string? key) =>
        key is not null && key.Length > KnowledgeKeyPrefix.Length
        && key.StartsWith(KnowledgeKeyPrefix, StringComparison.Ordinal)
        && key.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}
