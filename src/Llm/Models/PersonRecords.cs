namespace TheKrystalShip.Llm.Models;

/// <summary>One entry of a list field of a person's profile: a person, a place or a pet.</summary>
/// <param name="Name">What identifies the entry within its list.</param>
/// <param name="Relation">A person's relation to the person the profile is about.</param>
/// <param name="Kind">A pet's kind.</param>
/// <param name="Address">A place's address.</param>
/// <param name="Birthday">A person's birthday, <c>yyyy-MM-dd</c> or <c>MM-dd</c>.</param>
public sealed record PersonEntryRecord(string Name, string? Relation, string? Kind, string? Address, string? Birthday);

/// <summary>
/// One field of a person's profile that holds something. The field's definition (its label and type) is the
/// host's; the store keeps what the field holds under its key.
/// </summary>
/// <param name="Key">The field's key, as the host files it.</param>
/// <param name="Value">What a field of one value holds; null for a list.</param>
/// <param name="Entries">What a list field holds; null for a field of one value.</param>
/// <param name="WrittenAt">When it was written.</param>
/// <param name="Origin">The conversation it was written in; null when the person wrote it by hand.</param>
/// <param name="Plugin">The plugin that wrote it.</param>
public sealed record PersonFactRecord(
    string Key,
    string? Value,
    IReadOnlyList<PersonEntryRecord>? Entries,
    DateTimeOffset WrittenAt,
    string? Origin,
    string Plugin);
