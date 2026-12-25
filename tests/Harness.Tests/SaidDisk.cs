using TheKrystalShip.Harness.Shell.Commands;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A disk that holds what a test says and nothing else, so that no command is read by what lies on this machine.</summary>
internal sealed class SaidDisk(string[] folders, params string[] files) : CommandDisk
{
    /// <summary>The scripts it holds, by their paths.</summary>
    public Dictionary<string, string> Scripts { get; init; } = [];

    public override string? Script(string path, int most) => Scripts.TryGetValue(path, out var text) && text.Length <= most ? text : null;

    public override bool? HasFolder(string path) => folders.Contains(path) ? true : HasFile(path) ? false : null;

    public override bool HasFile(string path) => files.Contains(path);

    public override IReadOnlyList<string>? FilesIn(string folder, int most) =>
        [.. files.Where(f => DownloadList.FolderOf(f) == folder).Select(f => f[folder.Length..])];
}
