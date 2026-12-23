using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Shell;

namespace TheKrystalShip.Harness.Hooks;

/// <summary>How a script ended by itself.</summary>
/// <param name="ExitCode">Its exit code.</param>
/// <param name="Output">What it printed.</param>
/// <param name="Error">What it wrote to its standard error.</param>
internal sealed record ScriptEnd(int ExitCode, string Output, string Error);

/// <summary>
/// The operators' scripts: one file each in the state directory, <c>&lt;state&gt;/hooks/&lt;agent&gt;/&lt;hook&gt;</c>, beside the agents'
/// knowledge. The file is the script, so what is changed there by hand is what runs next.
/// </summary>
public sealed class HookScripts(IOptions<HarnessOptions> options, HarnessState state)
{
    /// <summary>The most a script may print before it is stopped.</summary>
    private const long MaxOutputBytes = 1024 * 1024;

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly HookOptions _options = options.Value.Hooks;
    private readonly string _root = Path.Combine(state.Directory, "hooks");

    /// <summary>Whether this host runs scripts.</summary>
    public bool Offered => _options.Offered;

    /// <summary>How long one run may take.</summary>
    public TimeSpan TimeLimit => _options.Timeout;

    /// <summary>Where the script of <paramref name="hook"/> of <paramref name="agent"/> is kept.</summary>
    public string PathOf(string agent, string hook) => Path.Combine(FolderOf(agent), hook);

    /// <summary>The script as its file stands; null when it is not there.</summary>
    public string? Find(string agent, string hook)
    {
        try
        {
            return File.ReadAllText(PathOf(agent, hook));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The script as its file stands.</summary>
    /// <exception cref="InvalidOperationException">The file cannot be read, which breaks the hook.</exception>
    public string Read(string agent, string hook) =>
        Find(agent, hook) ?? throw new InvalidOperationException($"its script {PathOf(agent, hook)} cannot be read.");

    /// <summary>Keeps a script, replacing the one that stood: whole at once, so a turn runs the one or the other.</summary>
    public void Save(string agent, string hook, string script)
    {
        MakeFolder(FolderOf(agent));
        var path = PathOf(agent, hook);
        Write(path + ".new", script);
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>Removes a script.</summary>
    public void Remove(string agent, string hook)
    {
        if (Directory.Exists(FolderOf(agent)))
            File.Delete(PathOf(agent, hook));
    }

    /// <summary>
    /// Runs <paramref name="script"/> with <paramref name="input"/> on its standard input and waits for its end. Cancelled, it is
    /// ended with everything it started.
    /// </summary>
    /// <exception cref="InvalidOperationException">It could not start, or printed without end.</exception>
    internal async Task<ScriptEnd> RunAsync(string agent, string script, byte[] input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = DirectoryOf(agent);
        var run = Path.Combine(_root, ".runs", Guid.NewGuid().ToString("N"));
        MakeFolder(run);
        try
        {
            var (file, read, error) = (Path.Combine(run, "script"), Path.Combine(run, "input"), Path.Combine(run, "error"));
            Write(file, script);
            await File.WriteAllBytesAsync(read, input, cancellationToken);
            // What it is given comes from a file, so a script that never reads it ends like any other.
            var command = $"{(script.StartsWith("#!", StringComparison.Ordinal) ? "" : "bash ")}{Quoted(file)} <{Quoted(read)} 2>{Quoted(error)}";
            var process = ShellProcess.Start(
                "hook_" + Path.GetFileName(run), command, directory, Path.Combine(run, "output.log"), Timeout.InfiniteTimeSpan, MaxOutputBytes);
            await using var stop = cancellationToken.Register(process.Stop);
            var (end, code) = await process.Ended;
            cancellationToken.ThrowIfCancellationRequested();
            if (end == ShellEnd.TooMuchOutput)
                throw new InvalidOperationException("it printed without end.");
            // Bash names the file of the run in what it says of the script, a path that is gone by the time it is read.
            return new ScriptEnd(code, HeadOf(process.Output), HeadOf(error).Replace(file, "script", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }

    /// <summary>The folder the scripts of <paramref name="agent"/> run in.</summary>
    internal string DirectoryOf(string agent)
    {
        if (string.IsNullOrWhiteSpace(_options.Directory))
        {
            MakeFolder(FolderOf(agent));
            return FolderOf(agent);
        }

        return Path.GetFullPath(_options.Directory);
    }

    private string FolderOf(string agent) => Path.Combine(_root, AgentFolder.NameOf(agent));

    private static void MakeFolder(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, OwnerOnly);
    }

    // A browser's text area ends its lines as Windows does, which bash reads as part of each command.
    private static void Write(string path, string script)
    {
        File.WriteAllText(path, script.ReplaceLineEndings("\n").TrimEnd('\n') + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, OwnerOnly);
    }

    private static string HeadOf(string path)
    {
        if (!File.Exists(path))
            return "";
        using var file = File.OpenRead(path);
        var buffer = new byte[64 * 1024];
        return Encoding.UTF8.GetString(buffer, 0, file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)).Trim();
    }

    private static string Quoted(string path) => $"'{path.Replace("'", "'\\''", StringComparison.Ordinal)}'";
}
