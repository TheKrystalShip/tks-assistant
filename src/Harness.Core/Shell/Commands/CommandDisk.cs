namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>What the disk says of a path before a command runs. This one says nothing, and what it does not say is not known.</summary>
internal class CommandDisk
{
    public static CommandDisk None { get; } = new();

    /// <summary>Whether a folder is there; null where that is not known.</summary>
    public virtual bool? HasFolder(string path) => null;

    /// <summary>Whether a file is there; false where that is not known.</summary>
    public virtual bool HasFile(string path) => false;

    /// <summary>The names of the files in a folder; null for one with more than <paramref name="most"/>, or that cannot be read.</summary>
    public virtual IReadOnlyList<string>? FilesIn(string folder, int most) => null;

    /// <summary>The text of a file; null for one that is longer than <paramref name="most"/>, holds no text, or cannot be read.</summary>
    public virtual string? Script(string path, int most) => null;

    /// <summary>The path with every link on the way to it followed.</summary>
    public virtual string Real(string path) => path;
}

/// <summary>The disk of this machine.</summary>
internal sealed class HostDisk : CommandDisk
{
    public static HostDisk Instance { get; } = new();

    // More links than these lead in a circle.
    private const int MostLinks = 40;

    public override bool? HasFolder(string path) => Directory.Exists(path) ? true : File.Exists(path) ? false : null;

    public override bool HasFile(string path) => File.Exists(path);

    public override IReadOnlyList<string>? FilesIn(string folder, int most)
    {
        try
        {
            var names = Directory.EnumerateFiles(folder).Take(most + 1).Select(f => Path.GetFileName(f)).ToList();
            return names.Count > most ? null : names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public override string? Script(string path, int most)
    {
        try
        {
            // A pipe or a device has no length, and reading one may wait for ever.
            if (new FileInfo(path) is not { Exists: true, Length: > 0 and var length } || length > most)
                return null;
            var text = File.ReadAllText(path);
            return text.Contains('\0', StringComparison.Ordinal) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public override string Real(string path)
    {
        var left = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var real = "/";
        for (var links = 0; left.TryPop(out var name);)
        {
            if (name == "..")
            {
                real = Path.GetDirectoryName(real) ?? "/";
                continue;
            }

            var next = Path.Combine(real, name);
            if (name == "." || new FileInfo(next).LinkTarget is not { } target)
            {
                real = name == "." ? real : next;
                continue;
            }

            if (++links > MostLinks)
                return path;
            real = target.StartsWith('/') ? "/" : real;
            foreach (var part in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
                left.Push(part);
        }

        return real;
    }
}
