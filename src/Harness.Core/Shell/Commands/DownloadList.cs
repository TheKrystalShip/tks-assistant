namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>
/// What the commands of a conversation downloaded, so that a later one that runs it is known. A download is kept as the path of its
/// file, as the pattern of several, or, where the command did not say its name, as something in a folder.
/// </summary>
internal sealed class DownloadList
{
    // The most of each that are kept, the last ones.
    private const int MostMade = 200;
    private const int MostOthers = 4000;

    // The most files a folder may hold for those that lay in it before to be told apart from a download without a name.
    private const int MostThere = 1000;

    public static DownloadList None { get; } = new([], []);

    private DownloadList(IReadOnlyList<string> made, IReadOnlyList<string> others) => (Made, Others) = (made, others);

    /// <summary>The downloads: paths, patterns of paths, and folders with <see cref="BashMarks.Unknown"/> for the name.</summary>
    public IReadOnlyList<string> Made { get; }

    /// <summary>
    /// The files that a pattern or a folder of <see cref="Made"/> takes in and that are none: those the person let run, and those that lay
    /// there before.
    /// </summary>
    public IReadOnlyList<string> Others { get; }

    /// <summary>The list once a command that was read so may run.</summary>
    public DownloadList With(CommandReading reading, CommandDisk disk)
    {
        var fresh = reading.Downloads.Where(d => !d.Contains('\n', StringComparison.Ordinal)).ToList();
        var others = Others.Where(o => !fresh.Exists(d => !IsNameless(d) && Covers(d, o))).ToList();
        var made = Made.Except(fresh).Concat(fresh).ToList();
        foreach (var folder in fresh.Where(IsNameless).Except(Made).Select(FolderOf))
            others.AddRange((disk.FilesIn(folder, MostThere) ?? []).Select(name => folder + name).Where(file => !made.Exists(m => !IsNameless(m) && Covers(m, file))));
        // What the person let run is a download no more, and what they were not shown is one still.
        made.RemoveAll(reading.Ran.Contains);
        others.AddRange(reading.Ran.Where(r => !r.Contains('\n', StringComparison.Ordinal) && made.Exists(m => Covers(m, r))));
        return new DownloadList([.. made.TakeLast(MostMade)], [.. others.Distinct(StringComparer.Ordinal).TakeLast(MostOthers)]);
    }

    /// <summary>The list as lines of a file, which <see cref="From"/> reads.</summary>
    public IEnumerable<string> Lines() => Made.Select(m => "+" + m).Concat(Others.Select(o => "-" + o));

    public static DownloadList From(IReadOnlyCollection<string> lines) =>
        new([.. lines.Where(l => l.StartsWith('+')).Select(l => l[1..])], [.. lines.Where(l => l.StartsWith('-')).Select(l => l[1..])]);

    /// <summary>Whether a download is only known to lie in a folder.</summary>
    public static bool IsNameless(string download) => download.EndsWith($"/{BashMarks.Unknown}", StringComparison.Ordinal);

    /// <summary>The folder of a path, with its slash.</summary>
    public static string FolderOf(string path) => path[..(path.LastIndexOf('/') + 1)];

    /// <summary>Whether <paramref name="file"/> is, or may be, what a download of the list is.</summary>
    public static bool Covers(string download, string file) =>
        download == file || (IsNameless(download) ? FolderOf(download) == FolderOf(file) : PathPattern.Is(download) && PathPattern.MayMeet(download, file));
}
