namespace TheKrystalShip.Agent.Contracts;

// The agent's knowledge: sections of reference notes that belong to the agent, read in every person's conversations with it
// and written and confirmed by the people who manage it. docs/harness-protocol.md is the prose of this contract.

/// <summary>The limits and spellings of the agent's knowledge.</summary>
public static class KnowledgeLimits
{
    /// <summary>The most words a section's text holds.</summary>
    public const int MaxWords = 300;

    /// <summary>The text every section's key starts with; the rest is letters, digits and hyphens.</summary>
    public const string KeyPrefix = "kn-";

    /// <summary>The most characters of a key.</summary>
    public const int MaxKeyLength = 64;

    /// <summary>A section the assistant's model wrote.</summary>
    public const string WrittenByAssistant = "assistant";

    /// <summary>A section a person wrote, or changed by hand.</summary>
    public const string WrittenByPerson = "person";
}

/// <summary>Where a section's text came from.</summary>
public sealed record KnowledgeSourceInfo
{
    /// <summary>The source's title.</summary>
    public string Title { get; set; } = "";

    /// <summary>The address the text came from.</summary>
    public string? Address { get; set; }

    /// <summary>The source's licence.</summary>
    public string? Licence { get; set; }

    /// <summary>The line that credits the source, which a section carries wherever it is read.</summary>
    public string? Attribution { get; set; }
}

/// <summary>One section of the agent's knowledge: a heading, its text, and where it came from.</summary>
public sealed record KnowledgeSection
{
    /// <summary>The section's key, <c>kn-</c> and then letters, digits and hyphens.</summary>
    public string Key { get; set; } = "";

    /// <summary>The section's heading: the question or trouble as people ask it, naming its subject.</summary>
    public string Heading { get; set; } = "";

    /// <summary>The section's text, at most <see cref="KnowledgeLimits.MaxWords"/> words.</summary>
    public string Text { get; set; } = "";

    /// <summary>What the section is about; for KGSM, the game.</summary>
    public string? Subject { get; set; }

    /// <summary>The title of the source the section came from; sections of one group list together.</summary>
    public string Group { get; set; } = "";

    /// <summary>
    /// What the section is for, the word a tool of the agent's asks its notes by (for KGSM, <c>trouble</c> or
    /// <c>settings</c>); a section with none is read whatever is asked.
    /// </summary>
    public string? Kind { get; set; }

    public KnowledgeSourceInfo? Source { get; set; }

    /// <summary>Whether the section waits for confirmation. A draft is searched by nobody.</summary>
    public bool Draft { get; set; }

    /// <summary>Set on a draft taken out during review, which is dropped when its write-up is confirmed.</summary>
    public bool? Out { get; set; }

    /// <summary>The write-up the section belongs to, the drafts of one source.</summary>
    public string? WriteUp { get; set; }

    /// <summary>The key of the confirmed section a draft disagrees with.</summary>
    public string? Differs { get; set; }

    /// <summary>One of <see cref="KnowledgeLimits.WrittenByAssistant"/> and <see cref="KnowledgeLimits.WrittenByPerson"/>.</summary>
    public string WrittenBy { get; set; } = KnowledgeLimits.WrittenByPerson;

    /// <summary>The conversation it was written in, by the id a surface opens it with.</summary>
    public string? Conversation { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    public DateTimeOffset? ConfirmedAt { get; set; }
}

/// <summary>The confirmed sections of an agent's knowledge, by group and then heading.</summary>
public sealed record KnowledgeList
{
    public IReadOnlyList<KnowledgeSection> Sections { get; set; } = [];

    /// <summary>The most words a section's text holds.</summary>
    public int MaxWords { get; set; } = KnowledgeLimits.MaxWords;
}

/// <summary>The drafts of one source, written together and confirmed as one piece.</summary>
public sealed record KnowledgeWriteUp
{
    public string Id { get; set; } = "";

    /// <summary>The source's title.</summary>
    public string Title { get; set; } = "";

    public KnowledgeSourceInfo? Source { get; set; }

    public string? Conversation { get; set; }

    /// <summary>The write-up's own words on what it left out of the source.</summary>
    public string? LeftOut { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    /// <summary>Its drafts, those taken out included.</summary>
    public IReadOnlyList<KnowledgeSection> Sections { get; set; } = [];
}

/// <summary>The write-ups waiting for confirmation, newest first.</summary>
public sealed record KnowledgeDrafts
{
    public IReadOnlyList<KnowledgeWriteUp> WriteUps { get; set; } = [];
}

/// <summary>The body of the request that writes a section. The key is the route's.</summary>
public sealed record KnowledgeWrite
{
    /// <summary>Required: the section's heading.</summary>
    public string? Heading { get; set; }

    /// <summary>The section's text; at most <see cref="KnowledgeLimits.MaxWords"/> words.</summary>
    public string? Text { get; set; }

    /// <summary>Absent keeps the subject the section has; empty leaves it with none.</summary>
    public string? Subject { get; set; }

    /// <summary>Absent keeps the kind the section has; empty leaves it with none.</summary>
    public string? Kind { get; set; }

    /// <summary>The source's title; a new section with none is grouped under its subject, or "Notes".</summary>
    public string? Group { get; set; }

    /// <summary>
    /// Absent keeps the source the section has. One with no title takes the section's group as its title. On a draft
    /// it becomes the source of every draft of the write-up, which has one source.
    /// </summary>
    public KnowledgeSourceInfo? Source { get; set; }

    /// <summary>Writes a new section only: refused with <c>conflict</c> when the key already holds one.</summary>
    public bool? Create { get; set; }

    /// <summary>Takes a draft out of its write-up, or puts it back; applies to a draft only.</summary>
    public bool? Out { get; set; }
}
