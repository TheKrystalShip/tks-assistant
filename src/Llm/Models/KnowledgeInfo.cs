namespace TheKrystalShip.Llm.Models;

/// <summary>
/// What makes a memory entry a section of an agent's knowledge (<see cref="MemoryOwners.Knowledge"/>): the summary is the
/// section's heading and the body its text.
/// </summary>
/// <param name="Draft">Whether it waits for confirmation: a draft is kept and listed for the people who manage the knowledge, and searched by nobody.</param>
/// <param name="Subject">What the section is about; for KGSM, the game.</param>
/// <param name="Group">The title of the source the section came from; sections of one group list together.</param>
/// <param name="Source">Where the text came from.</param>
/// <param name="WriteUp">The id tying one source's drafts together; kept after the write-up is confirmed.</param>
/// <param name="Differs">The key of the confirmed section this draft disagrees with.</param>
/// <param name="Out">Whether a draft was taken out during review: it is dropped when its write-up is confirmed.</param>
/// <param name="LeftOut">The write-up's own words on what it left out of the source.</param>
/// <param name="ConfirmedAt">When a person confirmed it, or wrote it by hand.</param>
/// <param name="WrittenBy"><see cref="KnowledgeWriters.Assistant"/> or <see cref="KnowledgeWriters.Person"/>.</param>
/// <param name="Kind">
/// What the section is for, the word a tool of the agent's asks its notes by (for KGSM, <c>trouble</c> or
/// <c>settings</c>); a section with none is read whatever is asked.
/// </param>
public sealed record KnowledgeInfo(
    bool Draft,
    string? Subject,
    string Group,
    KnowledgeSource? Source,
    string? WriteUp,
    string? Differs,
    bool Out,
    string? LeftOut,
    DateTimeOffset? ConfirmedAt,
    string WrittenBy,
    string? Kind = null);

/// <summary>Where a section's text came from: the source's title and address, its licence, and the line that credits it.</summary>
public sealed record KnowledgeSource(string Title, string? Address, string? Licence, string? Attribution);

/// <summary>Who wrote a section of the knowledge.</summary>
public static class KnowledgeWriters
{
    /// <summary>The assistant's model wrote it, as a draft.</summary>
    public const string Assistant = "assistant";

    /// <summary>A person wrote it, or changed what the model wrote.</summary>
    public const string Person = "person";
}
