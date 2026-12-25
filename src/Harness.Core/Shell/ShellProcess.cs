using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TheKrystalShip.Harness.Shell;

/// <summary>How a command ended.</summary>
internal enum ShellEnd
{
    /// <summary>By itself, with an exit code.</summary>
    Exited,

    /// <summary>Its time ran out.</summary>
    TimedOut,

    /// <summary>It was stopped.</summary>
    Stopped,

    /// <summary>It printed more than a command may.</summary>
    TooMuchOutput,
}

/// <summary>
/// One command: bash in a session of its own, so that everything it starts is one process group and ends with it. What it
/// prints, both streams in the order written, goes to a file, the hidden values marked before any of it is kept or shown.
/// </summary>
internal sealed partial class ShellProcess
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Drain = TimeSpan.FromMilliseconds(200);

    // How much of its output's end is kept for the line that is shown while it runs.
    private const int MostOfTheEnd = 2048;

    private readonly Process _process;
    private readonly CancellationTokenSource _stop = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly long _maxBytes;
    private readonly ShellSecrets? _secrets;
    private readonly SecretSet? _began;
    private readonly Lock _ending = new();
    private byte[] _end = [];
    private volatile bool _flooded;

    private ShellProcess(Process process, string id, string output, TimeSpan timeout, long maxBytes, ShellSecrets? secrets)
    {
        _secrets = secrets;
        _began = secrets?.Current;
        _mark = Encoding.UTF8.GetBytes($"{Mark}={id}\0");
        _process = process;
        _maxBytes = maxBytes;
        Output = output;
        Ended = RunAsync(timeout);
    }

    /// <summary>The file its output is written to.</summary>
    public string Output { get; }

    /// <summary>The last line it printed, short enough for a progress line, the values of <paramref name="secrets"/> marked.</summary>
    public string LastLine(SecretSet secrets)
    {
        byte[] end;
        lock (_ending)
            end = _end;
        return ShellOutput.LastLineOf(end, secrets);
    }

    /// <summary>Completes once the command and everything it started has ended and its output is written.</summary>
    public Task<(ShellEnd End, int ExitCode)> Ended { get; }

    /// <summary>How long it has run.</summary>
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

    // In the environment of everything the command starts, by which a process that left its group is still known as its own.
    private const string Mark = "TKS_SHELL_ID";

    private readonly byte[] _mark;

    // Runs the command where it can change the shell's own folder, and writes that folder and how each command of the last pipe
    // ended beside the output. On one line, so bash counts the command's own lines from 1.
    private const string Wrapper =
        "__tks_command=$(<\"$1\") __tks_base=$2 __tks_state=$2.state; rm -f -- \"$1\"; set --; echo $$ >\"$__tks_base.pid\"; "
        // "stop <id>" within a longer command: the harness reads the mark and reports nothing of what the model stopped itself.
        + "stop() { case $1 in sh_*) local b=${__tks_base%/*}/$1; if [ -e \"$b.pid\" ]; then : >\"$b.stopped\"; "
        + "kill -TERM -- -$(<\"$b.pid\") 2>/dev/null; echo \"Stopped $1.\"; else echo \"$1 is not running.\"; fi;; *) command stop \"$@\";; esac; }; "
        + "trap '__tks_last=$?; { pwd; echo \"${__tks_pipe[*]}\"; } 2>/dev/null >\"$__tks_state\"; exit $__tks_last' EXIT; "
        + "eval \"$__tks_command\"$'\\n__tks_code=$? __tks_pipe=(\"${PIPESTATUS[@]}\")'; exit ${__tks_code:-$?}";

    private static string StateOf(string output) => Path.ChangeExtension(output, ".state");

    private static string CommandOf(string output) => Path.ChangeExtension(output, ".sh");

    /// <summary>Whether another command of the conversation stopped this one with <c>stop</c>.</summary>
    public bool StoppedByCommand => File.Exists(Path.ChangeExtension(Output, ".stopped"));

    // What stood beside the output while the command ran.
    private void Tidy()
    {
        foreach (var extension in new[] { ".pid", ".sh" })
            File.Delete(Path.ChangeExtension(Output, extension));
    }

    /// <summary>
    /// The folder the command ended in and how each command of its last pipe ended; null when it ended without saying, as one
    /// that was stopped does. Read once.
    /// </summary>
    public (string Directory, IReadOnlyList<int> Pipe)? TakeState()
    {
        var path = StateOf(Output);
        try
        {
            var lines = File.ReadAllLines(path);
            File.Delete(path);
            return lines.Length < 2
                ? null
                : (lines[0], [.. lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => int.Parse(n, System.Globalization.CultureInfo.InvariantCulture))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether a variable of the harness's environment is one of its own settings, which no command is given.</summary>
    public static bool Withholds(string variable) => variable.Contains("__", StringComparison.Ordinal);

    /// <summary>
    /// Starts <paramref name="command"/> in <paramref name="directory"/>, with <paramref name="variables"/> in its environment beside
    /// the harness's own. What it prints is kept with the values of <paramref name="secrets"/> marked, as they are known by then.
    /// </summary>
    /// <exception cref="Exception">The process could not be started.</exception>
    public static ShellProcess Start(
        string id, string command, string directory, string output, TimeSpan timeout, long maxBytes,
        IReadOnlyDictionary<string, string>? variables = null, ShellSecrets? secrets = null)
    {
        var start = new ProcessStartInfo("env")
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        // A service ignores SIGPIPE and its children with it, and bash cannot take that back: "seq 9 | head -1" would then end in
        // an error of seq's.
        start.ArgumentList.Add("--default-signal=PIPE");
        start.ArgumentList.Add("setsid");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add("-c");
        // One pipe for both streams keeps their order. The command is a bash of its own, so that what bash says of a command
        // it cannot parse is in the output too.
        start.ArgumentList.Add("exec bash -c \"$1\" bash \"$2\" \"$3\" 2>&1");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add(Wrapper);
        // The command is read from a file and is in no process's arguments: "pkill -f app.py" would find itself there.
        File.WriteAllText(CommandOf(output), command);
        start.ArgumentList.Add(CommandOf(output));
        start.ArgumentList.Add(Path.ChangeExtension(output, null));

        // The harness's own settings, its model server's key among them, are named Section__Key and stay with it.
        foreach (var name in start.Environment.Keys.Where(Withholds).ToList())
            start.Environment.Remove(name);
        foreach (var (name, value) in variables ?? new Dictionary<string, string>())
            start.Environment[name] = value;
        // Nobody is at a terminal: no colours, no pager, no prompt.
        start.Environment["TERM"] = "dumb";
        start.Environment[Mark] = id;
        // The folder by the name it was given: bash keeps a link's own path only when told it.
        start.Environment["PWD"] = directory;
        start.Environment["NO_COLOR"] = "1";
        start.Environment["PAGER"] = "cat";
        start.Environment["GIT_PAGER"] = "cat";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";

        var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start.");
        process.StandardInput.Close();
        return new ShellProcess(process, id, output, timeout, maxBytes, secrets);
    }

    /// <summary>Ends the command and everything it started.</summary>
    public void Stop() => _stop.Cancel();

    /// <summary>Ends the command at once, without waiting for it to end itself.</summary>
    public void Kill()
    {
        Signal(SigKill);
        KillStrays();
    }

    private async Task<(ShellEnd, int)> RunAsync(TimeSpan timeout)
    {
        var pump = PumpAsync();
        var end = ShellEnd.Exited;
        using var limit = new CancellationTokenSource(timeout);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, _stop.Token);
        try
        {
            await _process.WaitForExitAsync(either.Token);
        }
        catch (OperationCanceledException)
        {
            end = _flooded ? ShellEnd.TooMuchOutput : _stop.IsCancellationRequested ? ShellEnd.Stopped : ShellEnd.TimedOut;
            Signal(SigTerm);
            await Task.WhenAny(_process.WaitForExitAsync(CancellationToken.None), Task.Delay(Grace));
        }

        // The last of the output of a command that ended by itself, then whatever it left running.
        if (end == ShellEnd.Exited)
            await Task.WhenAny(pump, Task.Delay(Drain));
        Signal(SigKill);
        KillStrays();
        await _process.WaitForExitAsync(CancellationToken.None);
        // A process of another account may hold the pipe open for good, so the wait is bounded.
        await Task.WhenAny(pump, Task.Delay(Grace));
        var code = _process.ExitCode;
        _process.Dispose();
        await Task.WhenAny(pump, Task.Delay(Grace));
        HideWritten();
        Tidy();
        return (end, code);
    }

    // A value the command itself wrote into the project is known by now, and was not when it was printed.
    private void HideWritten()
    {
        try
        {
            if (_secrets?.Refresh() is { } now && !ReferenceEquals(now, _began))
                ShellOutput.Hide(Output, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Erased with its conversation, or the disk is full: what is read of it is hidden as it is read.
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await using var file = new FileStream(Output, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var hiding = new SecretStream(() => _secrets?.Recent ?? SecretSet.Empty);
            try
            {
                var buffer = new byte[16 * 1024];
                long written = 0;
                int read;
                while ((read = await _process.StandardOutput.BaseStream.ReadAsync(buffer)) > 0)
                {
                    if (written >= _maxBytes)
                        continue;
                    await KeepAsync(file, hiding.Take(buffer.AsSpan(0, read)));
                    written += read;
                    if (written >= _maxBytes)
                    {
                        _flooded = true;
                        _stop.Cancel();
                    }
                }
            }
            finally
            {
                // What waited for more of a value belongs to the output too, however it ended.
                await KeepAsync(file, hiding.End());
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe was closed under the read when the process was let go.
        }
    }

    private async Task KeepAsync(FileStream file, byte[] text)
    {
        if (text.Length == 0)
            return;
        await file.WriteAsync(text);
        await file.FlushAsync();
        // A line may come in pieces, so the last line with anything on it is looked for in more than the last of them.
        lock (_ending)
            _end = [.. _end[^Math.Min(_end.Length, MostOfTheEnd)..], .. text.AsSpan(Math.Max(0, text.Length - MostOfTheEnd))];
    }

    private const int SigKill = 9;
    private const int SigTerm = 15;

    // setsid makes bash the leader of a group of its own, whose number is its process id.
    private void Signal(int signal)
    {
        try
        {
            _ = SendSignal(-_process.Id, signal);
        }
        catch (InvalidOperationException)
        {
            // Already ended and let go.
        }
    }

    // A server that made a session of its own (a build server, a daemon) is no longer in the group. Looked for again while any is
    // found, since one may start another meanwhile.
    private void KillStrays()
    {
        for (var round = 0; round < 5; round++)
        {
            var found = false;
            foreach (var folder in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(folder), out var pid))
                    continue;
                try
                {
                    if (File.ReadAllBytes(Path.Combine(folder, "environ")).AsSpan().IndexOf(_mark) < 0)
                        continue;
                    found = true;
                    _ = SendSignal(pid, SigKill);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another account's, or ended meanwhile.
                }
            }
            if (!found)
                return;
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int SendSignal(int pid, int signal);
}
