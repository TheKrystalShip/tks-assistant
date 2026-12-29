using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// One mount of the file space the model reads with <c>read</c>, <c>grep</c> and <c>glob</c> and changes with
/// <c>write</c> and <c>edit</c> (<see cref="FileTools"/>). A mount answers paths relative to itself, without a leading
/// slash, the empty path being the mount; the tools put <see cref="Path"/> in front of everything it answers. What it
/// cannot answer is a failure whose text the model reads as it is.
/// </summary>
public interface IFileMount
{
    /// <summary>Where the mount stands: an absolute path such as <c>/conversation/attachments</c>, no trailing slash.</summary>
    string Path { get; }

    /// <summary>What it holds, one line the listing of <c>/</c> shows beside it.</summary>
    string About { get; }

    /// <summary>Whether <c>write</c> and <c>edit</c> may change its files.</summary>
    bool Writable { get; }

    /// <summary>A path of the mount as the model is shown it.</summary>
    string Shown(string inside) => inside.Length == 0 ? Path : $"{Path}/{inside}";

    /// <summary>
    /// The path within the mount of a file the system knows by <paramref name="path"/>, which starts with a slash and has no other mount's
    /// name before it; null when it is none of the mount's. A mount that shows its own paths alone has none.
    /// </summary>
    string? InsideOf(string path) => null;

    /// <summary>
    /// A file's lines, <paramref name="limit"/> of them from line <paramref name="offset"/> (1-based; a negative offset
    /// counts from the end), or a folder's entries.
    /// </summary>
    Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>The files under <paramref name="inside"/> whose paths match <paramref name="pattern"/>, newest first, at most <paramref name="limit"/>.</summary>
    Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken);

    /// <summary>The lines that match <paramref name="query"/>, as grep finds them.</summary>
    Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken);

    /// <summary>A file's whole text and version, which a change is made against.</summary>
    Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the person with <see cref="FileWrite.Ask"/>, then writes the file if it is still the version read, and answers
    /// the undo that writes back what it held. A mount that is not <see cref="Writable"/> is never asked.
    /// </summary>
    Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken);
}

/// <summary>A file's lines or a folder's entries.</summary>
public sealed record FileView
{
    /// <summary>Whether the path is a folder, whose <see cref="Entries"/> are listed.</summary>
    public bool Folder { get; init; }

    /// <summary>How many lines the whole file holds.</summary>
    public int TotalLines { get; init; }

    /// <summary>The lines read, each with its number, in order.</summary>
    public IReadOnlyList<NumberedLine> Lines { get; init; } = [];

    /// <summary>The folder's entries.</summary>
    public IReadOnlyList<FolderItem> Entries { get; init; } = [];

    /// <summary>Sentences the mount knows about what was read, printed under the answer.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>A picture the file is, shown to the model for the rest of the turn in place of lines; null for text.</summary>
    public LlmImage? Picture { get; init; }

    /// <summary>
    /// What the file is when it is neither text nor a picture a read can show, as the result names it after the path:
    /// <c>a video (video/mp4, 12 MB), which you cannot watch</c>. Null for any file a read shows.
    /// </summary>
    public string? Unread { get; init; }

    /// <summary>Whether the lines are a document's text, a PDF's, which the read's outcome names.</summary>
    public bool Document { get; init; }

    /// <summary>The window of <paramref name="text"/>'s lines a read asks for: <paramref name="limit"/> lines from <paramref name="offset"/>, negative from the end.</summary>
    public static FileView Window(string text, int offset, int limit, IReadOnlyList<string>? notes = null)
    {
        var lines = FileShape.SplitLines(text);
        var start = offset > 0 ? offset : Math.Max(1, lines.Count + offset + 1);
        var count = Math.Max(0, Math.Min(limit, lines.Count - start + 1));
        return new FileView
        {
            TotalLines = lines.Count,
            Lines = [.. Enumerable.Range(start, count).Select(n => new NumberedLine(n, lines[n - 1]))],
            Notes = notes ?? [],
        };
    }
}

/// <summary>One line of a file and its number, from 1.</summary>
public sealed record NumberedLine(int Number, string Text);

/// <summary>One entry of a folder: its name, whether it is a folder, a file's size in bytes, and a few words beside it.</summary>
public sealed record FolderItem(string Name, bool Folder, long? Size = null, string? Label = null);

/// <summary>The files a glob found, newest first: each path relative to the mount, with a few words beside it.</summary>
public sealed record GlobFound(IReadOnlyList<FoundPath> Paths, bool Truncated = false, IReadOnlyList<string>? Notes = null);

/// <summary>A path a glob found, relative to the mount, and a label printed beside it.</summary>
public sealed record FoundPath(string Path, string? Label = null);

/// <summary>What a grep looks for, grep's options by their meaning, under <see cref="Inside"/>.</summary>
public sealed record GrepQuery
{
    public required string Pattern { get; init; }

    /// <summary>The file or folder searched, relative to the mount; empty for the whole mount.</summary>
    public string Inside { get; init; } = "";

    /// <summary>Only files whose name matches this glob.</summary>
    public string? Include { get; init; }

    public bool IgnoreCase { get; init; }

    public int Before { get; init; }

    public int After { get; init; }

    /// <summary>How many lines match in each file, instead of the lines.</summary>
    public bool Count { get; init; }

    /// <summary>The files that match, instead of the lines.</summary>
    public bool FilesOnly { get; init; }

    /// <summary>The most matching lines answered, over every file.</summary>
    public int Limit { get; init; } = 200;
}

/// <summary>What a grep found: its lines (paths relative to the mount), the counts for <c>-c</c>, and whether it stopped short.</summary>
public sealed record GrepFound(
    IReadOnlyList<GrepHit> Matches,
    IReadOnlyList<GrepTally>? Counts = null,
    bool Truncated = false,
    bool Incomplete = false,
    IReadOnlyList<string>? Notes = null);

/// <summary>A line grep prints: a match, or context around one.</summary>
public sealed record GrepHit(string Path, int Line, string Text, bool Context = false);

/// <summary>How many lines of one file match.</summary>
public sealed record GrepTally(string Path, int Count);

/// <summary>A file's whole text, the version a write checks, and whether it exists at all.</summary>
public sealed record FileContent(string Text, string? Version, bool Exists = true, IReadOnlyList<string>? Notes = null);

/// <summary>A change to one file, as the tools hand it to its mount.</summary>
public sealed record FileWrite
{
    /// <summary>The tool making it: <c>write</c> or <c>edit</c>.</summary>
    public required string Tool { get; init; }

    /// <summary>The file, relative to the mount.</summary>
    public required string Inside { get; init; }

    /// <summary>The whole text the file holds afterwards.</summary>
    public required string Content { get; init; }

    /// <summary>The whole text it held when read: the undo writes it back.</summary>
    public required string Before { get; init; }

    /// <summary>The version it was read at.</summary>
    public string? Version { get; init; }

    /// <summary>What the person is asked: the permission, its pattern, a title, a summary and the diff.</summary>
    public required FileAsk Ask { get; init; }
}

/// <summary>A change's permission ask, as the permission engine takes it.</summary>
/// <param name="Permission">The permission: the tool's name.</param>
/// <param name="Pattern">What it acts on: the file's whole path.</param>
/// <param name="Title">The action as a person reads it.</param>
/// <param name="Summary">The sentence the person decides on.</param>
/// <param name="Edit">The file before and after, for a surface's diff.</param>
public sealed record FileAsk(string Permission, string Pattern, string Title, string Summary, ChangeEdit Edit);

/// <summary>What writing a file came to: the undo that writes back what it held, or a conflict when it changed since it was read.</summary>
public sealed record FileWritten(JsonElement? Undo, bool Conflict = false, IReadOnlyList<string>? Notes = null);

/// <summary>
/// Runs the file tools of a turn over mounts of its own beside the conversation's tool results, which the loop holds and
/// hands it as <c>results</c>. A host whose files are reached through its own machinery (an agent's server, the person's
/// attachments) supplies one on the turn (<see cref="AgentTurn.Files"/>).
/// </summary>
public interface IFileToolHost
{
    /// <summary>Answers a call of <c>read</c>, <c>write</c>, <c>edit</c>, <c>grep</c> or <c>glob</c>.</summary>
    Task<ToolOutput> ExecuteAsync(LlmToolCall call, IFileMount results, CancellationToken cancellationToken);
}
