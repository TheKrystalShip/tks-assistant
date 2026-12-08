namespace TheKrystalShip.Agent.Contracts;

// The index of an agent's mount (AgentMount.Indexed): what the harness keeps of each file under the agent and the person,
// and the calls a person's surface makes on it. Paths are relative to the mount, without a leading slash, as the mount
// gives them. A reader ignores every property it does not know.

/// <summary>Who wrote a row's text (<see cref="FileIndexRow.TextBy"/>).</summary>
public static class FileTextSources
{
    /// <summary>The file's own text, read by the harness from a document or a text file.</summary>
    public const string Document = "document";

    /// <summary>A picture's description, written by the image reader.</summary>
    public const string Reader = "reader";

    /// <summary>A picture's description the person wrote; a reading never replaces it.</summary>
    public const string Person = "person";

    /// <summary>The person deleted the description, and nothing reads the picture again until they ask.</summary>
    public const string None = "none";
}

/// <summary>One file of the index.</summary>
public sealed record FileIndexRow
{
    public string Path { get; set; } = "";

    /// <summary>The file's version as the mount gave it.</summary>
    public string Version { get; set; } = "";

    /// <summary>One of <see cref="FileKinds"/>.</summary>
    public string Kind { get; set; } = FileKinds.Other;

    public string? MimeType { get; set; }

    /// <summary>The day, <c>yyyy-MM-dd</c>.</summary>
    public string? Day { get; set; }

    public string? Place { get; set; }

    public long? Size { get; set; }

    /// <summary>
    /// A picture's description, or a document's own text. A list carries a picture's description and leaves a document's text
    /// out; reading the row carries either.
    /// </summary>
    public string? Text { get; set; }

    /// <summary>Who wrote <see cref="Text"/>: one of <see cref="FileTextSources"/>; absent while nothing has.</summary>
    public string? TextBy { get; set; }

    /// <summary>The image reader's model, when it wrote the description.</summary>
    public string? TextModel { get; set; }

    /// <summary>When a reader or the person wrote the text; absent for a document's own.</summary>
    public DateTimeOffset? TextAt { get; set; }

    /// <summary>Whether the file has been read: a picture has a description (or its person deleted it), a document or text file its text.</summary>
    public bool Read { get; set; }

    /// <summary>Whether the file has the vectors it can have under the embedding model now.</summary>
    public bool Embedded { get; set; }
}

/// <summary>What the index holds of one kind of file.</summary>
public sealed record FileIndexCount
{
    /// <summary>One of <see cref="FileKinds"/>.</summary>
    public string Kind { get; set; } = "";

    public int Total { get; set; }

    /// <summary>
    /// How many hold everything the index gives their kind now: a document or text file its text and vectors, a picture its
    /// description while descriptions are on and its vector while the embedding model embeds pictures. A kind the index gives
    /// nothing, and a file that failed at its version, count as read.
    /// </summary>
    public int Read { get; set; }

    /// <summary>How many wait for something the index gives their kind; zero for a kind it gives nothing.</summary>
    public int Waiting { get; set; }

    /// <summary>How many hold the vectors they can have under the embedding model now.</summary>
    public int Embedded { get; set; }
}

/// <summary>The answer to listing the index: counts by kind, and a page of its rows, newest first.</summary>
public sealed record FileIndexList
{
    /// <summary>The mount's path, which a row's path is relative to.</summary>
    public string Mount { get; set; } = "";

    public IReadOnlyList<FileIndexCount> Counts { get; set; } = [];

    public IReadOnlyList<FileIndexRow> Rows { get; set; } = [];

    /// <summary>Whether more rows follow the page.</summary>
    public bool More { get; set; }

    /// <summary>Whether the slow pass writes descriptions (<c>Harness:DescribePictures</c>).</summary>
    public bool Describing { get; set; }

    /// <summary>The embedding model the vectors are read under; absent where the host has none.</summary>
    public string? EmbeddingModel { get; set; }

    /// <summary>Whether the embedding model embeds pictures. When it does not, a picture is found by name, day, folder, place and description.</summary>
    public bool EmbedsPictures { get; set; }
}

/// <summary>A description the person writes (<see cref="FileTextSources.Person"/>).</summary>
public sealed record FileDescriptionWrite
{
    public string Path { get; set; } = "";

    public string Text { get; set; } = "";
}

/// <summary>A file of the index; absent is every file the call may apply to.</summary>
public sealed record FileIndexPath
{
    public string? Path { get; set; }
}

/// <summary>How many files a pass takes in one call.</summary>
public sealed record FileIndexLimit
{
    public int Limit { get; set; } = 32;

    /// <summary>For the slow pass: one picture to describe, whatever the switch for describing says; absent describes the newest waiting.</summary>
    public string? Path { get; set; }
}

/// <summary>What asking the mount what changed found.</summary>
public sealed record FileIndexSync
{
    /// <summary>Files added or changed, now waiting to be read.</summary>
    public int Changed { get; set; }

    /// <summary>Files the mount no longer holds, whose rows were deleted.</summary>
    public int Removed { get; set; }

    /// <summary>How many files the index holds after.</summary>
    public int Total { get; set; }
}

/// <summary>What a pass did: the files it took, and how many still wait.</summary>
public sealed record FileIndexProgress
{
    public int Done { get; set; }

    public int Waiting { get; set; }
}
