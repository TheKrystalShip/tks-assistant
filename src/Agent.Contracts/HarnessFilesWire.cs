namespace TheKrystalShip.Agent.Contracts;

// An agent's files: the mount it declares in its definition, and the bodies of the hidden storage tools the
// harness calls behind its own read, write, edit, grep and glob. They follow the compatibility rule of PluginProfile:
// a reader ignores every property it does not know. Every path in them is relative to the mount, without a leading
// slash; the empty path is the mount itself.

/// <summary>
/// Where an agent's files stand in the file space the model reads: one mount, its path and whether the harness may
/// write to it. The agent answers the hidden storage tools (<see cref="AgentFileTools"/>) behind it.
/// </summary>
public sealed record AgentMount
{
    /// <summary>The path the files are under, such as <c>/servers</c>: absolute, one or more segments, no trailing slash.</summary>
    public string Path { get; set; } = "";

    /// <summary>Whether <c>write</c> and <c>edit</c> may change files under it; a mount is read-only by default.</summary>
    public bool Writable { get; set; }

    /// <summary>What the files are, one line the listing of <c>/</c> shows beside the mount; absent shows none.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether the harness keeps an index of the mount's files (<c>files_changes</c> says what changed,
    /// <see cref="FileIndexList"/> is what the person sees): a file is found by what it shows or says as well as by its
    /// name. A mount is not indexed by default.
    /// </summary>
    public bool Indexed { get; set; }

    /// <summary>
    /// Whose the index of an indexed mount is (<see cref="MountIndexScopes"/>): each person's own, the default, for files
    /// that are each person's; or one the agent keeps for everyone it serves, for files that are the same for all.
    /// </summary>
    public string? IndexScope { get; set; }
}

/// <summary>Whose an indexed mount's index is (<see cref="AgentMount.IndexScope"/>).</summary>
public static class MountIndexScopes
{
    /// <summary>Each person's own, under the agent and the person: the default.</summary>
    public const string Person = "person";

    /// <summary>One index under the agent alone, for everyone it serves.</summary>
    public const string Shared = "shared";
}

/// <summary>The names of the hidden tools an agent answers behind its mount, which the harness calls as the person.</summary>
public static class AgentFileTools
{
    /// <summary>A file's lines, or a folder's entries: <see cref="FilesReadRequest"/>, <see cref="FilesReadAnswer"/>.</summary>
    public const string Read = "files_read";

    /// <summary>A file's whole text and its version, for a change: <see cref="FilesContentRequest"/>, <see cref="FilesContentAnswer"/>.</summary>
    public const string Content = "files_content";

    /// <summary>A file's whole text replaced: <see cref="FilesWriteRequest"/>, <see cref="FilesWriteAnswer"/>.</summary>
    public const string Write = "files_write";

    /// <summary>The files whose paths match a glob: <see cref="FilesGlobRequest"/>, <see cref="FilesGlobAnswer"/>.</summary>
    public const string Glob = "files_glob";

    /// <summary>The lines that match a regular expression: <see cref="FilesGrepRequest"/>, <see cref="FilesGrepAnswer"/>.</summary>
    public const string Grep = "files_grep";

    /// <summary>
    /// A picture's or a document's bytes, which <c>files_read</c> said it is: <see cref="FilesBytesRequest"/>,
    /// <see cref="FilesBytesAnswer"/>. Called only for a file of kind <see cref="FileKinds.Picture"/> or
    /// <see cref="FileKinds.Document"/>.
    /// </summary>
    public const string Bytes = "files_bytes";

    /// <summary>
    /// What changed in the mount since the harness last asked, for a mount declared <see cref="AgentMount.Indexed"/>:
    /// <see cref="FilesChangesRequest"/>, <see cref="FilesChangesAnswer"/>.
    /// </summary>
    public const string Changes = "files_changes";

    /// <summary>Every hidden storage tool, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } = [Read, Content, Write, Glob, Grep, Bytes, Changes];
}

/// <summary>What <see cref="FilesReadAnswer.Kind"/> says a path is, told by the file's bytes, not its name.</summary>
public static class FileKinds
{
    /// <summary>A text file, answered as lines.</summary>
    public const string File = "file";

    public const string Folder = "folder";

    /// <summary>A picture, whose bytes <c>files_bytes</c> answers for the harness to show the model.</summary>
    public const string Picture = "picture";

    /// <summary>A PDF, whose bytes <c>files_bytes</c> answers for the harness to read its text.</summary>
    public const string Document = "document";

    /// <summary>A video, which the model cannot watch.</summary>
    public const string Video = "video";

    /// <summary>Any other file that is not text, which the model cannot read.</summary>
    public const string Other = "other";
}

/// <summary>The arguments of <c>files_read</c>.</summary>
public sealed record FilesReadRequest
{
    /// <summary>The file or folder, relative to the mount; empty for the mount itself.</summary>
    public string Path { get; set; } = "";

    /// <summary>The first line, from 1; a negative offset counts from the end (-100 is the last 100 lines); absent is 1.</summary>
    public int? Offset { get; set; }

    /// <summary>The most lines to answer.</summary>
    public int Limit { get; set; } = 2000;
}

/// <summary>The answer to <c>files_read</c>: a file's lines or a folder's entries.</summary>
public sealed record FilesReadAnswer
{
    /// <summary><see cref="FileKinds.File"/> or <see cref="FileKinds.Folder"/>.</summary>
    public string Kind { get; set; } = FileKinds.File;

    /// <summary>How many lines the whole file holds.</summary>
    public int TotalLines { get; set; }

    /// <summary>The lines asked for, each with its number, in order.</summary>
    public IReadOnlyList<FileLine>? Lines { get; set; }

    /// <summary>The folder's entries.</summary>
    public IReadOnlyList<FolderEntry>? Entries { get; set; }

    /// <summary>Sentences the agent knows about what was read, printed under the answer.</summary>
    public IReadOnlyList<string>? Notes { get; set; }

    /// <summary>A file's media type, such as <c>image/jpeg</c>, for a file that is not text; absent for text and folders.</summary>
    public string? MimeType { get; set; }

    /// <summary>A file's size in bytes, for a file that is not text; absent when it is not known.</summary>
    public long? Size { get; set; }
}

/// <summary>One line of a file.</summary>
public sealed record FileLine
{
    /// <summary>The line's number, from 1.</summary>
    public int Number { get; set; }

    public string Text { get; set; } = "";
}

/// <summary>One entry of a folder.</summary>
public sealed record FolderEntry
{
    public string Name { get; set; } = "";

    /// <summary>Whether the entry is a folder.</summary>
    public bool Folder { get; set; }

    /// <summary>A file's size in bytes; absent for a folder or when it is not known.</summary>
    public long? Size { get; set; }
}

/// <summary>The arguments of <c>files_content</c>.</summary>
public sealed record FilesContentRequest
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";
}

/// <summary>The answer to <c>files_content</c>: the whole text of a file, which a change is made against.</summary>
public sealed record FilesContentAnswer
{
    /// <summary>The whole text; empty for a file that does not exist.</summary>
    public string Content { get; set; } = "";

    /// <summary>What <c>files_write</c> checks the file still is; absent for a file that does not exist.</summary>
    public string? Version { get; set; }

    /// <summary>Whether the file exists. A file that does not is made by a write, when the agent allows it.</summary>
    public bool Exists { get; set; } = true;

    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>The arguments of <c>files_write</c>, and of the undo of a change the harness made.</summary>
public sealed record FilesWriteRequest
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";

    /// <summary>The whole text the file holds afterwards.</summary>
    public string Content { get; set; } = "";

    /// <summary>
    /// The version <c>files_content</c> answered; the write is refused as a conflict when the file is no longer it. Absent
    /// writes whatever the file holds: an undo, or a file read as absent.
    /// </summary>
    public string? Version { get; set; }
}

/// <summary>The answer to <c>files_write</c>.</summary>
public sealed record FilesWriteAnswer
{
    /// <summary>The file's version after the write; absent when nothing was written.</summary>
    public string? Version { get; set; }

    /// <summary>Whether the file changed since its version was read, so nothing was written.</summary>
    public bool Conflict { get; set; }

    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>The arguments of <c>files_glob</c>.</summary>
public sealed record FilesGlobRequest
{
    /// <summary>
    /// The glob: <c>*</c> within one name, <c>**</c> across folders, <c>?</c> one character, <c>{a,b}</c> either. Without a
    /// <c>/</c> it matches a file's name in any folder; with one, its path from <see cref="Path"/>.
    /// </summary>
    public string Pattern { get; set; } = "";

    /// <summary>The folder searched, relative to the mount; absent searches the whole mount.</summary>
    public string? Path { get; set; }

    /// <summary>The most paths to answer.</summary>
    public int Limit { get; set; } = 200;
}

/// <summary>The answer to <c>files_glob</c>: the files found, newest first.</summary>
public sealed record FilesGlobAnswer
{
    public IReadOnlyList<GlobPath> Paths { get; set; } = [];

    /// <summary>Whether more files match than are answered.</summary>
    public bool Truncated { get; set; }

    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>One file a glob found.</summary>
public sealed record GlobPath
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";

    /// <summary>A few words printed beside the path, such as <c>a reference file the game does not read</c>; absent prints none.</summary>
    public string? Label { get; set; }
}

/// <summary>The arguments of <c>files_grep</c>, grep's options by their meaning.</summary>
public sealed record FilesGrepRequest
{
    /// <summary>The regular expression, as grep -E takes it.</summary>
    public string Pattern { get; set; } = "";

    /// <summary>The file or folder searched, relative to the mount; absent searches the whole mount.</summary>
    public string? Path { get; set; }

    /// <summary>Only files whose name matches this glob (--include).</summary>
    public string? Include { get; set; }

    /// <summary>-i: match regardless of case.</summary>
    public bool IgnoreCase { get; set; }

    /// <summary>-B: lines of context before each match.</summary>
    public int Before { get; set; }

    /// <summary>-A: lines of context after each match.</summary>
    public int After { get; set; }

    /// <summary>-c: how many lines match in each file, instead of the lines.</summary>
    public bool Count { get; set; }

    /// <summary>-l: the files that match, instead of the lines.</summary>
    public bool FilesOnly { get; set; }

    /// <summary>The most matching lines to answer, over every file.</summary>
    public int Limit { get; set; } = 200;
}

/// <summary>The answer to <c>files_grep</c>.</summary>
public sealed record FilesGrepAnswer
{
    /// <summary>The matching lines and their context, file by file, in line order.</summary>
    public IReadOnlyList<GrepMatch> Matches { get; set; } = [];

    /// <summary>For a count, how many lines match in each file that has any.</summary>
    public IReadOnlyList<GrepCount>? Counts { get; set; }

    /// <summary>Whether more lines match than are answered.</summary>
    public bool Truncated { get; set; }

    /// <summary>Whether the search stopped before every file was read.</summary>
    public bool Incomplete { get; set; }

    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>One line grep printed.</summary>
public sealed record GrepMatch
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";

    /// <summary>The line's number, from 1.</summary>
    public int Line { get; set; }

    public string Text { get; set; } = "";

    /// <summary>Whether the line is context around a match rather than a match.</summary>
    public bool Context { get; set; }
}

/// <summary>How many lines of one file match.</summary>
public sealed record GrepCount
{
    public string Path { get; set; } = "";

    public int Count { get; set; }
}

/// <summary>
/// The undo the harness keeps with a change it made to an agent's file: <c>files_write</c> of the text the file held
/// before. Its JSON is the undo call every agent's change carries, <c>{ tool, arguments }</c>.
/// </summary>
public sealed record FilesUndo
{
    public string Tool { get; set; } = AgentFileTools.Write;

    public FilesWriteRequest Arguments { get; set; } = new();
}

/// <summary>The arguments of <c>files_bytes</c>.</summary>
public sealed record FilesBytesRequest
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";
}

/// <summary>
/// The answer to <c>files_bytes</c>: the file's bytes and media type. A picture is answered as the model should see it:
/// at most 2048 pixels on its longer side, its orientation applied and the camera's metadata dropped
/// (<c>kgsm-docs/decisions/0071</c>); the harness decodes nothing.
/// </summary>
public sealed record FilesBytesAnswer
{
    public string MimeType { get; set; } = "";

    /// <summary>The bytes, base64 in JSON.</summary>
    public byte[] Data { get; set; } = [];

    /// <summary>Sentences the agent knows about the file, printed under the answer.</summary>
    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>The arguments of <c>files_changes</c>.</summary>
public sealed record FilesChangesRequest
{
    /// <summary>
    /// The cursor the last answer gave; absent asks for every file the mount holds. The harness gives back exactly what it
    /// was given.
    /// </summary>
    public string? Since { get; set; }

    /// <summary>The most changed files to answer in one page.</summary>
    public int Limit { get; set; } = 500;
}

/// <summary>
/// The answer to <c>files_changes</c>: the files that were added or changed since the cursor, newest first, the paths of the
/// files the mount no longer holds, and where to ask next. A file counts as changed when its <see cref="FileChange.Version"/>
/// is not the one the harness holds.
/// </summary>
public sealed record FilesChangesAnswer
{
    public IReadOnlyList<FileChange> Changed { get; set; } = [];

    /// <summary>The files the mount no longer holds, relative to the mount.</summary>
    public IReadOnlyList<string> Removed { get; set; } = [];

    /// <summary>What the next request carries as <see cref="FilesChangesRequest.Since"/>; absent leaves the harness's cursor as it is.</summary>
    public string? Cursor { get; set; }

    /// <summary>Whether more changes wait: the harness asks again from <see cref="Cursor"/> before it takes the pass as done.</summary>
    public bool More { get; set; }

    public IReadOnlyList<string>? Notes { get; set; }
}

/// <summary>One file that was added or changed.</summary>
public sealed record FileChange
{
    /// <summary>The file, relative to the mount.</summary>
    public string Path { get; set; } = "";

    /// <summary>
    /// What the mount calls the file's state, such as its modification time and size: a file whose version differs from the
    /// one the harness holds is read again.
    /// </summary>
    public string Version { get; set; } = "";

    /// <summary>One of <see cref="FileKinds"/>, told by the file's bytes.</summary>
    public string Kind { get; set; } = FileKinds.Other;

    /// <summary>A file's media type, such as <c>image/jpeg</c>; absent when it is not known.</summary>
    public string? MimeType { get; set; }

    /// <summary>The day the file was made or taken, in the person's zone, <c>yyyy-MM-dd</c>; absent when it is not known.</summary>
    public string? Day { get; set; }

    /// <summary>Where it was taken, as the mount says it (a city, a region, a country); absent when it is not known.</summary>
    public string? Place { get; set; }

    /// <summary>The file's size in bytes; absent when it is not known.</summary>
    public long? Size { get; set; }
}
