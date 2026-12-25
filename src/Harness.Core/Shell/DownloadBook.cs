using TheKrystalShip.Harness.Shell.Commands;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The lists of what the commands of each conversation downloaded, a file for each. Calls of one step, and a conversation and its
/// sub-agents, write to the same one, so a list is read and written again as one act.
/// </summary>
internal sealed class DownloadBook
{
    private readonly Lock _gate = new();

    public DownloadList Of(string path)
    {
        lock (_gate)
            return File.Exists(path) ? DownloadList.From(File.ReadAllLines(path)) : DownloadList.None;
    }

    /// <summary>Takes into a list what a command that may run downloads, and what it runs out of it.</summary>
    public void Keep(string path, CommandReading reading, CommandDisk disk)
    {
        if (reading.Downloads.Count == 0 && reading.Ran.Count == 0)
            return;
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, Of(path).With(reading, disk).Lines());
        }
    }

    public void Erase(string path)
    {
        lock (_gate)
        {
            // The folder is made with its first list.
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
