namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The bounds of a person's profile fields. Like the memories, they live in the conversation store's database
/// file.
/// </summary>
public class PersonOptions
{
    public const string Section = "Person";

    /// <summary>The longest a field's value, or one attribute of a list's entry, may be.</summary>
    public int MaxValueLength { get; set; } = 200;

    /// <summary>The most entries a list field may hold.</summary>
    public int MaxEntries { get; set; } = 30;
}
