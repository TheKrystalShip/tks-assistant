using System.ComponentModel;
using System.Diagnostics;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// A file as the last commit of its git repository holds it, whatever lies in the folder now. The repository may come from a
/// stranger, so git reads the one object asked for and nothing its settings could have it run or fetch.
/// </summary>
internal static class GitHead
{
    /// <summary>
    /// The text of <paramref name="path"/> at <c>HEAD</c>; null where there is no repository, no commit or no such file in it, where it
    /// is longer than <paramref name="most"/> characters, and where git is missing, refuses or takes longer than
    /// <paramref name="patience"/>.
    /// </summary>
    public static string? Text(string path, int most, TimeSpan patience)
    {
        if (patience <= TimeSpan.Zero)
            return null;

        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-C", Path.GetDirectoryName(path)!, "cat-file", "blob", $"HEAD:./{Path.GetFileName(path)}" })
            start.ArgumentList.Add(argument);
        // Neither the harness's keys nor a GIT_DIR that would name another repository.
        foreach (var name in start.Environment.Keys.Where(k => k is not ("PATH" or "HOME")).ToList())
            start.Environment.Remove(name);
        // A promised object that is missing would otherwise be fetched, with a command the repository's settings may name. An older git
        // knows only the second, a list of the protocols it may use.
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "none";

        try
        {
            using var git = Process.Start(start)!;
            // Its end ends the reading.
            using var late = new CancellationTokenSource(patience);
            using var stop = late.Token.Register(() => Stop(git));
            var text = new char[most + 1];
            var length = git.StandardOutput.ReadBlock(text, 0, text.Length);
            if (length > most)
            {
                Stop(git);
                return null;
            }

            git.WaitForExit();
            return git.ExitCode == 0 ? new string(text, 0, length) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return null;
        }
    }

    private static void Stop(Process git)
    {
        try
        {
            git.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It has ended by itself.
        }
    }
}
