namespace TheKrystalShip.Agent.Contracts;

// The agent's knowledge: an index of directories of documents that belongs to the agent, read in every person's
// conversations with it and managed by the host's operators, who also confirm the drafts the assistant writes.
// docs/harness-protocol.md is the prose of this contract.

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

    /// <summary>Takes a draft out of its write-up, or puts it back; applies to a draft only.</summary>
    public bool? Out { get; set; }
}

/// <summary>The limits of an upload into the agent's folder.</summary>
public static class KnowledgeUploads
{
    /// <summary>The largest file the front and the harness read for one upload, in bytes.</summary>
    public const int MaxBytes = 32 * 1024 * 1024;
}

/// <summary>The kinds of source an agent's knowledge reads (<see cref="KnowledgeSource.Kind"/>).</summary>
public static class KnowledgeSourceKinds
{
    /// <summary>The agent's own folder, the one place anything is written; its id is <see cref="FolderId"/>.</summary>
    public const string Folder = "folder";

    /// <summary>A directory of the machine an operator added; it is only read.</summary>
    public const string Directory = "directory";

    /// <summary>The id of the agent's folder, the <c>{source}</c> of its routes.</summary>
    public const string FolderId = "folder";
}

/// <summary>The rule a name an operator gives a directory keeps (<see cref="KnowledgeDirectoryAdd.Name"/>).</summary>
public static class KnowledgeSourceNames
{
    /// <summary>The longest a name may be.</summary>
    public const int MaxLength = 48;

    /// <summary>The start of the ids the harness gives a directory added with no name; no name may take it.</summary>
    public const string GeneratedPrefix = "dir-";

    /// <summary>
    /// Why <paramref name="name"/> breaks the rule, in a sentence; null when it keeps it: 1 to <see cref="MaxLength"/> of
    /// <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>-</c> and <c>_</c>, starting with a letter or digit, never
    /// <see cref="KnowledgeSourceKinds.FolderId"/> and never starting <see cref="GeneratedPrefix"/>.
    /// </summary>
    public static string? Problem(string name)
    {
        if (name.Length is 0 or > MaxLength)
            return $"A directory's name is 1 to {MaxLength} characters.";
        if (!name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_'))
            return "A directory's name is made of a-z, 0-9, '.', '-' and '_'.";
        if (name[0] is '.' or '-' or '_')
            return "A directory's name starts with a letter or a digit.";
        if (name == KnowledgeSourceKinds.FolderId || name.StartsWith(GeneratedPrefix, StringComparison.Ordinal))
            return $"'{KnowledgeSourceKinds.FolderId}' and names starting '{GeneratedPrefix}' are the harness's own.";
        return null;
    }
}

/// <summary>What <see cref="KnowledgeDocumentRow.FileKind"/> says a document is.</summary>
public static class KnowledgeFileKinds
{
    public const string Text = "text";
    public const string Document = "document";
    public const string Picture = "picture";
    public const string Video = "video";
    public const string Other = "other";
}

/// <summary>Whether the index has read a document (<see cref="KnowledgeDocumentRow.State"/>).</summary>
public static class KnowledgeFileStates
{
    public const string Read = "read";
    public const string Waiting = "waiting";
    public const string Failed = "failed";
}

/// <summary>Who wrote a document's description (<see cref="KnowledgeDocumentRow.DescribedBy"/>).</summary>
public static class KnowledgeDescribers
{
    /// <summary>The image reader; a new reading replaces it.</summary>
    public const string Reader = "reader";

    /// <summary>An operator; no reading replaces it.</summary>
    public const string Operator = "operator";
}

/// <summary>Where a label comes from (<see cref="KnowledgeDocument.SubjectFrom"/>, <see cref="KnowledgeDocument.KindFrom"/>).</summary>
public static class KnowledgeLabelOrigins
{
    public const string Source = "source";
    public const string Folder = "folder";
    public const string Document = "document";
}

/// <summary>The most characters of an operator's description of a picture or other file.</summary>
public static class KnowledgeDescriptions
{
    public const int MaxCharacters = 4000;
}

/// <summary>One agent of the host and what its knowledge holds (<see cref="KnowledgeAgentList"/>).</summary>
public sealed record KnowledgeAgent
{
    public string Agent { get; set; } = "";

    public string Title { get; set; } = "";

    public int Sources { get; set; }

    public int Documents { get; set; }

    /// <summary>The write-ups waiting for confirmation.</summary>
    public int Drafts { get; set; }
}

/// <summary>The answer to <c>GET /knowledge/agents</c>: every agent of the host.</summary>
public sealed record KnowledgeAgentList
{
    public IReadOnlyList<KnowledgeAgent> Agents { get; set; } = [];
}

/// <summary>One source of an agent's knowledge: its folder, or a directory an operator added.</summary>
public sealed record KnowledgeSource
{
    /// <summary><see cref="KnowledgeSourceKinds.FolderId"/> for the agent's folder; for a directory, the engine's collection name.</summary>
    public string Id { get; set; } = "";

    /// <summary>One of <see cref="KnowledgeSourceKinds"/>.</summary>
    public string Kind { get; set; } = KnowledgeSourceKinds.Directory;

    /// <summary>The directory's absolute path; absent for the agent's folder.</summary>
    public string? Root { get; set; }

    /// <summary>The subject every document of the source carries unless a folder or document sets its own.</summary>
    public string? Subject { get; set; }

    /// <summary>The kind label every document of the source carries unless a folder or document sets its own.</summary>
    public string? KindLabel { get; set; }

    public int Folders { get; set; }

    public int Documents { get; set; }

    /// <summary>How many documents the index has read.</summary>
    public int Read { get; set; }

    /// <summary>How many documents wait to be read.</summary>
    public int Waiting { get; set; }

    /// <summary>How many documents could not be read.</summary>
    public int Failed { get; set; }

    /// <summary>The operator who added a directory.</summary>
    public string? AddedBy { get; set; }

    public DateTimeOffset? AddedAt { get; set; }

    /// <summary>When the source was last read.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>Whether the source is being read now.</summary>
    public bool Reading { get; set; }
}

/// <summary>The answer to <c>GET /knowledge</c>: an agent's sources, the folder first.</summary>
public sealed record KnowledgeSourceList
{
    public string Agent { get; set; } = "";

    public string Title { get; set; } = "";

    public IReadOnlyList<KnowledgeSource> Sources { get; set; } = [];

    /// <summary>The write-ups waiting for confirmation.</summary>
    public int Drafts { get; set; }
}

/// <summary>One directory of the machine, for choosing one to add.</summary>
public sealed record KnowledgeBrowseEntry
{
    public string Name { get; set; } = "";

    /// <summary>The directory's absolute path.</summary>
    public string Path { get; set; } = "";

    /// <summary>How many files it holds directly; absent when it could not be counted.</summary>
    public int? Files { get; set; }

    /// <summary>Whether it is a source of the agent already, or inside or above one.</summary>
    public bool Added { get; set; }
}

/// <summary>The answer to <c>GET /knowledge/browse</c>: the machine's directories under a path.</summary>
public sealed record KnowledgeBrowse
{
    public string Path { get; set; } = "/";

    /// <summary>The directory above; absent at the root.</summary>
    public string? Parent { get; set; }

    public IReadOnlyList<KnowledgeBrowseEntry> Entries { get; set; } = [];
}

/// <summary>The body of the request that adds a directory.</summary>
public sealed record KnowledgeDirectoryAdd
{
    /// <summary>An absolute path of an existing directory.</summary>
    public string Path { get; set; } = "";

    /// <summary>
    /// The source's id, the engine's collection name and the folder under <c>/knowledge</c> the model reads it at: 1 to 48
    /// of <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>-</c> and <c>_</c>, starting with a
    /// letter or digit, never <c>folder</c> and never starting <c>dir-</c>. Absent: <c>dir-</c> and eight hex digits of the
    /// path's hash.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>The subject its documents carry.</summary>
    public string? Subject { get; set; }

    /// <summary>The kind label its documents carry.</summary>
    public string? Kind { get; set; }
}

/// <summary>A file or folder of a source, by its path relative to the source's root; absent or empty is the source itself where a route allows it.</summary>
public sealed record KnowledgePath
{
    public string? Path { get; set; }
}

/// <summary>The body of the request that sets labels on a source, a folder or a document.</summary>
public sealed record KnowledgeLabels
{
    /// <summary>The folder or document; empty is the source.</summary>
    public string Path { get; set; } = "";

    /// <summary>Absent leaves the subject as it is; empty clears it.</summary>
    public string? Subject { get; set; }

    /// <summary>Absent leaves the kind label as it is; empty clears it.</summary>
    public string? Kind { get; set; }
}

/// <summary>An operator's description of a picture or other file; at most <see cref="KnowledgeDescriptions.MaxCharacters"/> characters.</summary>
public sealed record KnowledgeDescription
{
    public string Path { get; set; } = "";

    public string Text { get; set; } = "";
}

/// <summary>A Markdown document of the agent's folder, written whole.</summary>
public sealed record KnowledgeDocumentWrite
{
    /// <summary>Relative to the agent's folder.</summary>
    public string Path { get; set; } = "";

    public string Text { get; set; } = "";
}

/// <summary>The body of the request that confirms a write-up: the folder of the agent's folder its document is written into.</summary>
public sealed record KnowledgeConfirm
{
    /// <summary>Relative to the agent's folder; empty is the folder itself.</summary>
    public string Folder { get; set; } = "";
}

/// <summary>A folder of a source.</summary>
public sealed record KnowledgeFolder
{
    public string Path { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>The documents under it, however deep.</summary>
    public int Documents { get; set; }

    public string? Subject { get; set; }

    public string? Kind { get; set; }
}

/// <summary>A document of a source, as a list shows it.</summary>
public sealed record KnowledgeDocumentRow
{
    public string Path { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>One of <see cref="KnowledgeFileKinds"/>.</summary>
    public string FileKind { get; set; } = KnowledgeFileKinds.Other;

    /// <summary>How many passages the document is cut into.</summary>
    public int Passages { get; set; }

    public string? Subject { get; set; }

    /// <summary>The kind label.</summary>
    public string? Kind { get; set; }

    /// <summary>One of <see cref="KnowledgeFileStates"/>.</summary>
    public string State { get; set; } = KnowledgeFileStates.Waiting;

    public long? Size { get; set; }

    /// <summary>The day, <c>yyyy-MM-dd</c>.</summary>
    public string? Day { get; set; }

    public string? Place { get; set; }

    /// <summary>A picture's or other file's description: its first line in a list, the whole of it in a <see cref="KnowledgeDocument"/>.</summary>
    public string? Description { get; set; }

    /// <summary>One of <see cref="KnowledgeDescribers"/>.</summary>
    public string? DescribedBy { get; set; }

    public DateTimeOffset? ReadAt { get; set; }

    public string? EditedBy { get; set; }

    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>A PDF's pages.</summary>
    public int? Pages { get; set; }
}

/// <summary>A file or folder an operator took out of a source; it stays on disk.</summary>
public sealed record KnowledgeRemoved
{
    public string Path { get; set; } = "";

    public string? RemovedBy { get; set; }

    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>The answer to listing a folder of a source: its folders, documents and what was removed there, a page at a time.</summary>
public sealed record KnowledgeEntryList
{
    public string Source { get; set; } = "";

    public string Path { get; set; } = "";

    public IReadOnlyList<KnowledgeFolder> Folders { get; set; } = [];

    public IReadOnlyList<KnowledgeDocumentRow> Documents { get; set; } = [];

    public IReadOnlyList<KnowledgeRemoved> Removed { get; set; } = [];

    /// <summary>Whether more documents follow the page.</summary>
    public bool More { get; set; }
}

/// <summary>One passage a document is cut into.</summary>
public sealed record KnowledgePassage
{
    /// <summary>The heading path.</summary>
    public string Title { get; set; } = "";

    public string Text { get; set; } = "";
}

/// <summary>Where a document was adapted from.</summary>
public sealed record KnowledgeAttribution
{
    public string Title { get; set; } = "";

    public string? Address { get; set; }

    public string? Licence { get; set; }

    /// <summary>The line that credits the source, which a passage carries wherever it is read.</summary>
    public string? Credit { get; set; }
}

/// <summary>One document: what its row shows, its passages and where its labels come from.</summary>
public sealed record KnowledgeDocument
{
    public string Path { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>One of <see cref="KnowledgeFileKinds"/>.</summary>
    public string FileKind { get; set; } = KnowledgeFileKinds.Other;

    /// <summary>The passages the document is cut into, in order.</summary>
    public IReadOnlyList<KnowledgePassage> Passages { get; set; } = [];

    public string? Subject { get; set; }

    /// <summary>Where <see cref="Subject"/> comes from, one of <see cref="KnowledgeLabelOrigins"/>.</summary>
    public string? SubjectFrom { get; set; }

    /// <summary>The kind label.</summary>
    public string? Kind { get; set; }

    /// <summary>Where <see cref="Kind"/> comes from, one of <see cref="KnowledgeLabelOrigins"/>.</summary>
    public string? KindFrom { get; set; }

    /// <summary>One of <see cref="KnowledgeFileStates"/>.</summary>
    public string State { get; set; } = KnowledgeFileStates.Waiting;

    public long? Size { get; set; }

    /// <summary>The day, <c>yyyy-MM-dd</c>.</summary>
    public string? Day { get; set; }

    public string? Place { get; set; }

    public DateTimeOffset? ReadAt { get; set; }

    public string? EditedBy { get; set; }

    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>A PDF's pages.</summary>
    public int? Pages { get; set; }

    public KnowledgeAttribution? Attribution { get; set; }

    /// <summary>A picture's or other file's description, whole.</summary>
    public string? Description { get; set; }

    /// <summary>One of <see cref="KnowledgeDescribers"/>.</summary>
    public string? DescriptionBy { get; set; }

    /// <summary>The image reader's model, when it wrote the description.</summary>
    public string? DescriptionModel { get; set; }

    public DateTimeOffset? DescriptionAt { get; set; }

    /// <summary>The source text, for a Markdown document of the agent's folder.</summary>
    public string? Markdown { get; set; }

    /// <summary>Whether the document may be edited: a Markdown document of the agent's folder.</summary>
    public bool Editable { get; set; }
}

/// <summary>What the index holds of the folders a person gave an agent on their own computer, and the run that indexes them.</summary>
public sealed record KnowledgeFiles
{
    /// <summary>The folders, by path.</summary>
    public IReadOnlyList<KnowledgeFilesFolder> Folders { get; set; } = [];

    /// <summary>The files of them the index knows.</summary>
    public int Files { get; set; }

    /// <summary>Those whose text is in the index; the others are found by their names.</summary>
    public int WithText { get; set; }

    /// <summary>Those of them that wait to be found by their meaning.</summary>
    public int Waiting { get; set; }

    /// <summary>The passages that wait, which is what a run's time is counted in.</summary>
    public int WaitingPassages { get; set; }

    /// <summary>All the passages of the files.</summary>
    public int Passages { get; set; }

    /// <summary>Files that should have text and could not be read, by path; the first of them when there are many.</summary>
    public IReadOnlyList<KnowledgeFilesUnread> Unread { get; set; } = [];

    /// <summary>The run that is at it, or the last of this process; absent before the first.</summary>
    public KnowledgeIndexRun? Index { get; set; }
}

/// <summary>One folder of a person's.</summary>
public sealed record KnowledgeFilesFolder
{
    /// <summary>Its id as a source.</summary>
    public string Source { get; set; } = "";

    /// <summary>Its path, as the system writes it.</summary>
    public string Path { get; set; } = "";

    public int Files { get; set; }

    /// <summary>Files that are only in a cloud, which are not indexed.</summary>
    public int CloudOnly { get; set; }

    /// <summary>Whether it is not there now, as on a drive that was taken out. What the index holds of it stays.</summary>
    public bool Missing { get; set; }

    /// <summary>Whether it was not read whole yet.</summary>
    public bool New { get; set; }

    /// <summary>How many files were looked at, while it is read.</summary>
    public int? Looked { get; set; }

    /// <summary>How many there are to look at, while it is read.</summary>
    public int? ToLook { get; set; }
}

/// <summary>A file whose text could not be read.</summary>
public sealed record KnowledgeFilesUnread
{
    public string Path { get; set; } = "";

    /// <summary><c>locked</c>, <c>damaged</c>, <c>large</c> or <c>refused</c>.</summary>
    public string Why { get; set; } = "";
}

/// <summary>How near a passage of a person's files has to come to a message to stand beside it.</summary>
public sealed record KnowledgeMatch
{
    /// <summary>The least likeness, from 0 to 1, in the measure of the model that runs.</summary>
    public double? Floor { get; set; }
}

/// <summary>A run that gives every passage that waits its vector.</summary>
public sealed record KnowledgeIndexRun
{
    public bool Running { get; set; }

    /// <summary>The passages that waited as it began.</summary>
    public int Of { get; set; }

    public int Done { get; set; }

    public double Seconds { get; set; }

    /// <summary>Why it ended before the end, one of <see cref="KnowledgeIndexProblems"/>; absent when it did not, or was stopped.</summary>
    public string? Problem { get; set; }
}

/// <summary>Why a run ended before its end.</summary>
public static class KnowledgeIndexProblems
{
    /// <summary>The embedding model did not answer.</summary>
    public const string NoModel = "no-model";

    /// <summary>Anything else, which the log says.</summary>
    public const string Failed = "failed";
}
