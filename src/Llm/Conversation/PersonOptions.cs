namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The bounds of what the assistant knows about a person beside its memories: the profile's fields and the
/// situations. Like the memories, they live in the conversation store's database file.
/// </summary>
public class PersonOptions
{
    public const string Section = "Person";

    /// <summary>
    /// The most situations one person may hold at once. Every one is read on every turn, so this is a context
    /// budget; a new one past it is refused, never evicting one that still holds.
    /// </summary>
    public int MaxSituations { get; set; } = 12;

    /// <summary>The longest a field's value, or one attribute of a list's entry, may be.</summary>
    public int MaxValueLength { get; set; } = 200;

    /// <summary>The most entries a list field may hold.</summary>
    public int MaxEntries { get; set; } = 30;

    /// <summary>The longest a situation's line may be.</summary>
    public int MaxSituationLength { get; set; } = 200;
}
