using System.Security.Cryptography;
using System.Text;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>What a write into an agent's folder did.</summary>
public enum FolderOutcome
{
    /// <summary>It was written.</summary>
    Done,

    /// <summary>The name is taken: nothing is ever replaced but a Markdown document, edited.</summary>
    Taken,

    /// <summary>The path is not one the folder allows: it leaves the folder, names a link, or is not a name a document can have.</summary>
    Refused,

    /// <summary>The folder or document the path names is not there.</summary>
    Missing,

    /// <summary>An edit of a document that is not Markdown.</summary>
    NotMarkdown,
}

/// <summary>The outcome of a write, with the sentence a person reads and the path as the folder keeps it.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Sentence">The sentence for a refusal; null when done.</param>
/// <param name="Path">The written path, relative to the folder with <c>/</c> as separator.</param>
public sealed record FolderWrite(FolderOutcome Outcome, string? Sentence, string Path)
{
    internal static FolderWrite Done(string path) => new(FolderOutcome.Done, null, path);

    internal static FolderWrite Refuse(FolderOutcome outcome, string sentence, string path = "") => new(outcome, sentence, path);
}

/// <summary>
/// The agent's folder, the one place the harness writes anything of the agent's knowledge: <c>&lt;state&gt;/knowledge/&lt;agent&gt;/</c>.
/// Every write goes through this class and writes only under the folder's real path: each path is split into plain
/// names (no <c>..</c>, no absolute path), the real path of the directory written into is resolved with every symbolic
/// link followed, and a directory that is not under the folder's real path is refused. A file is created new
/// (<see cref="FileMode.CreateNew"/>: <c>O_CREAT | O_EXCL</c>, which follows no link and fails on a taken name); the one
/// overwrite is the edit of a Markdown document in place. Nothing is renamed, moved or deleted.
/// </summary>
public sealed class AgentFolder
{
    /// <summary>The longest a name of a folder or document is, in bytes.</summary>
    public const int MaxNameBytes = 200;

    private static readonly string[] MarkdownExtensions = [".md", ".markdown"];

    private readonly Lock _gate = new();

    private AgentFolder(string root) => Root = root;

    /// <summary>The folder's real path.</summary>
    public string Root { get; }

    /// <summary>
    /// The folder of <paramref name="agent"/> under <paramref name="stateDirectory"/>, created when it is not there. The agent's
    /// id names the folder only through <see cref="NameOf"/>, never as a path.
    /// </summary>
    public static AgentFolder Open(string stateDirectory, string agent)
    {
        var home = Path.Combine(Path.GetFullPath(stateDirectory), "knowledge", NameOf(agent));
        Directory.CreateDirectory(home);
        return new AgentFolder(RealPath(home));
    }

    /// <summary>
    /// The folder name of an agent's id: its letters, digits, dots, hyphens and underscores, with a short hash of the id
    /// after it when anything else was replaced, so two ids never share a folder.
    /// </summary>
    public static string NameOf(string agent)
    {
        var clean = new StringBuilder(agent.Length);
        var changed = false;
        foreach (var c in agent)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                clean.Append(c);
            }
            else
            {
                clean.Append('_');
                changed = true;
            }
        }

        var name = clean.ToString().TrimStart('.');
        if (name.Length != clean.Length)
            changed = true;
        if (name.Length == 0)
            name = "agent";
        if (!changed)
            return name;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(agent)))[..8];
        return $"{name}-{hash}";
    }

    /// <summary>A new folder at <paramref name="relative"/>; its parent exists in the folder.</summary>
    public FolderWrite CreateFolder(string relative)
    {
        lock (_gate)
        {
            if (Resolve(relative, out var parent, out var name, out var normal) is { } refused)
                return refused;
            var full = Path.Combine(parent, name);
            if (Entry(full) is not null)
                return FolderWrite.Refuse(FolderOutcome.Taken, $"\"{normal}\" is taken.", normal);
            Directory.CreateDirectory(full);
            return FolderWrite.Done(normal);
        }
    }

    /// <summary>A new file at <paramref name="relative"/> holding <paramref name="bytes"/>; its folder exists, and the name is free.</summary>
    public FolderWrite CreateFile(string relative, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (Resolve(relative, out var parent, out var name, out var normal) is { } refused)
                return refused;
            var full = Path.Combine(parent, name);
            try
            {
                using var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
            }
            catch (IOException) when (Entry(full) is not null)
            {
                return FolderWrite.Refuse(FolderOutcome.Taken, $"\"{normal}\" is taken.", normal);
            }

            return FolderWrite.Done(normal);
        }
    }

    /// <summary>
    /// Replaces the text of the Markdown document at <paramref name="relative"/>, in place: the one overwrite the folder
    /// allows. A file that is not Markdown, a link, or one that is not there is refused.
    /// </summary>
    public FolderWrite Replace(string relative, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (Resolve(relative, out var parent, out var name, out var normal) is { } refused)
                return refused;
            if (!IsMarkdown(name))
                return FolderWrite.Refuse(FolderOutcome.NotMarkdown, "Only a Markdown document can be edited.", normal);
            var full = Path.Combine(parent, name);
            if (Entry(full) is not { } entry || entry is DirectoryInfo)
                return FolderWrite.Refuse(FolderOutcome.Missing, $"There is no document \"{normal}\".", normal);
            if (entry.LinkTarget is not null)
                return FolderWrite.Refuse(FolderOutcome.Refused, $"\"{normal}\" is a link, which the folder never follows.", normal);
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.SetLength(0);
            stream.Write(bytes);
            return FolderWrite.Done(normal);
        }
    }

    /// <summary>
    /// The text of the Markdown document at <paramref name="relative"/>; null when it is not there, is not Markdown, is a
    /// link, or its real path leaves the folder.
    /// </summary>
    public string? ReadMarkdown(string relative)
    {
        lock (_gate)
        {
            if (Resolve(relative, out var parent, out var name, out _) is not null || !IsMarkdown(name))
                return null;
            var full = Path.Combine(parent, name);
            return Entry(full) is FileInfo { LinkTarget: null, Exists: true } ? File.ReadAllText(full) : null;
        }
    }

    /// <summary>The folder's directories under <paramref name="relative"/> ("" is the folder), names only, hidden ones left out.</summary>
    public IReadOnlyList<string> Folders(string relative)
    {
        var directory = relative.Length == 0 ? Root : Segments(relative) is { } parts ? Path.Combine([Root, .. parts]) : null;
        if (directory is null || !Directory.Exists(directory) || !Under(RealPath(directory)))
            return [];
        return [.. Directory.EnumerateDirectories(directory).Where(d => new DirectoryInfo(d).LinkTarget is null)
            .Select(d => Path.GetFileName(d)).Where(n => !n.StartsWith('.')).Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether <paramref name="name"/> is a Markdown file's name.</summary>
    public static bool IsMarkdown(string name) =>
        MarkdownExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The path split into plain names, <c>/</c>-joined; null when it is empty, absolute, holds an empty, <c>.</c> or
    /// <c>..</c> segment, a backslash, a control character or a hidden (dot-led) name, or a name past <see cref="MaxNameBytes"/>.
    /// </summary>
    public static string[]? Segments(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return null;
        var parts = relative.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part[0] == '.' || part.Contains('\\') || part.Any(char.IsControl)
                || Encoding.UTF8.GetByteCount(part) > MaxNameBytes || part != part.Trim())
                return null;
        }

        return parts;
    }

    // Splits the path, resolves the real path of the directory it is written into and checks it is under the folder.
    private FolderWrite? Resolve(string relative, out string parent, out string name, out string normal)
    {
        parent = name = normal = "";
        if (Segments(relative) is not { } parts)
            return FolderWrite.Refuse(FolderOutcome.Refused, "That is not a path inside the folder: a name is plain, and nothing is written outside the folder.", relative ?? "");
        normal = string.Join('/', parts);
        name = parts[^1];
        var directory = parts.Length == 1 ? Root : Path.Combine([Root, .. parts[..^1]]);
        if (!Directory.Exists(directory))
            return FolderWrite.Refuse(FolderOutcome.Missing, $"There is no folder \"{string.Join('/', parts[..^1])}\".", normal);
        parent = RealPath(directory);
        return Under(parent)
            ? null
            : FolderWrite.Refuse(FolderOutcome.Refused, "That path leaves the folder, and nothing is written outside it.", normal);
    }

    private bool Under(string real) =>
        real.Equals(Root, StringComparison.Ordinal) || real.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // What stands at a path, a link included and not followed; null when nothing does.
    private static FileSystemInfo? Entry(string full)
    {
        if (Directory.Exists(full))
            return new DirectoryInfo(full);
        var info = new FileInfo(full);
        return info.Exists || info.LinkTarget is not null ? info : null;
    }

    /// <summary>The path with every <c>..</c> resolved and every symbolic link on it followed.</summary>
    internal static string RealPath(string path)
    {
        var pending = new Stack<string>(Path.GetFullPath(path).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse());
        var resolved = Path.DirectorySeparatorChar.ToString();
        var followed = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".")
                continue;
            if (part == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? resolved;
                continue;
            }

            var next = Path.Combine(resolved, part);
            if (new FileInfo(next).LinkTarget is { } target)
            {
                if (++followed > 40)
                    throw new IOException($"Too many links in {path}.");
                // A relative target is read from the directory the link stands in; its parts take the link's place.
                if (Path.IsPathRooted(target))
                    resolved = Path.DirectorySeparatorChar.ToString();
                foreach (var each in target.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse())
                    pending.Push(each);
                continue;
            }

            resolved = next;
        }

        return resolved;
    }
}
