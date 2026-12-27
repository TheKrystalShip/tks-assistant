using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// Runs the <c>shell</c> tool's commands. A command its call waits for ends with the turn; one in the background belongs to
/// its conversation and, when it ends, puts a report in that conversation's inbox, which wakes it when no turn runs. What a
/// command prints is a file in the conversation's folder under the state directory's <c>shell</c>, which the file tools read, and
/// beside it stands the folder the conversation's next command starts in.
/// </summary>
internal sealed partial class ShellBook : IDisposable
{
    private readonly ShellOptions _options;
    private readonly TurnManager _turns;
    private readonly TimeProvider _clock;
    private readonly ILogger<ShellBook> _logger;
    private readonly ShellSecrets _secrets;
    private readonly IApprovalStore _approvals;
    private readonly PersonEvents _people;
    private readonly string _folder;
    private readonly ConcurrentDictionary<string, Running> _running = new(StringComparer.Ordinal);
    private readonly Lock _admit = new();
    private volatile bool _disposed;

    /// <summary>A command that runs: whose it is, and whether its end is reported.</summary>
    private sealed class Running(ShellRecord record, ShellProcess process)
    {
        public ShellRecord Record { get; } = record;
        public ShellProcess Process { get; } = process;
        public bool Background { get; set; }

        /// <summary>The marks that stood in the project's files before the command ran.</summary>
        public IReadOnlyList<MarkedLine> Marked { get; init; } = [];

        public volatile bool Quiet;

        /// <summary>The turn and the call that started it.</summary>
        public required (string Turn, string Call) By { get; init; }

        /// <summary>Whether the person's surfaces are told of it: one that ends in a moment is not worth a line.</summary>
        public volatile bool Told;

        public volatile bool StoppedByPerson;
    }

    public ShellBook(
        IOptions<HarnessOptions> options, HarnessState state, TurnManager turns, TimeProvider clock, ILogger<ShellBook> logger, ShellSecrets secrets,
        IApprovalStore approvals, PersonEvents people)
    {
        _people = people;
        _secrets = secrets;
        _approvals = approvals;
        _options = options.Value.Shell;
        _turns = turns;
        _clock = clock;
        _logger = logger;
        _folder = Path.Combine(state.Directory, "shell");
        turns.Shell = this;
        if (_options.Enabled && !_options.Offered)
            _logger.LogWarning("The shell is switched on, but it runs on Linux alone: no agent is offered it");
    }

    /// <summary>
    /// Tells the conversations whose background commands an earlier harness's end cut off, and removes old output. Called
    /// once, as the harness starts.
    /// </summary>
    public void Recover()
    {
        if (!_options.Offered || !Directory.Exists(_folder))
            return;

        // A turn may have started a command by now, whose files are not an earlier harness's.
        ILookup<string, string> left;
        lock (_admit)
            left = Directory.EnumerateFiles(_folder, "sh_*", SearchOption.AllDirectories)
                .Where(path => !_running.ContainsKey(Path.GetFileName(path).Split('.')[0]))
                .ToLookup(path => Path.GetExtension(path));
        foreach (var path in left[".hiding"])
            File.Delete(path);
        HideWhatWasCutOff(left[".pid"]);

        foreach (var path in left[".json"])
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllText(path), ShellJson.Default.ShellRecord) is { } record)
                    Tell(record, "cut-off", ShellTool.CutOff(record.Id) + "\n" + Shown(Path.ChangeExtension(path, ".log")));
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The record of a background command could not be read: {Path}", path);
            }
        }

        var before = DateTime.UtcNow - _options.KeepOutput;
        foreach (var old in new DirectoryInfo(_folder).EnumerateFiles("*.log", SearchOption.AllDirectories).Where(f => f.LastWriteTimeUtc < before))
            old.Delete();
    }

    // A command the harness's end cut off has its process id beside its output still, and that output may hold a value the command wrote.
    private void HideWhatWasCutOff(IEnumerable<string> processes)
    {
        var secrets = _secrets.Refresh();
        foreach (var path in processes)
        {
            try
            {
                if (Path.ChangeExtension(path, ".log") is var output && File.Exists(output))
                    ShellOutput.Hide(output, secrets);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "What a command that was cut off had printed could not be read: {Path}", path);
            }
        }
    }

    /// <summary>What is hidden from what the conversations' commands print and the file tools read.</summary>
    public ShellSecrets Secrets => _secrets;

    /// <summary>
    /// Runs a call of <c>shell</c> for the conversation in <paramref name="scope"/>, <paramref name="by"/> naming its turn and itself. With
    /// <paramref name="everyCommand"/> the person is asked whatever the settings and their earlier answers allow.
    /// </summary>
    public async Task<ToolResultPost> RunAsync(
        LlmToolCall call, (string Turn, string Call) by, SubagentScope scope, IAgentCallSession session, CancellationToken cancellationToken,
        bool everyCommand = false)
    {
        ShellArgs? args;
        try
        {
            args = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.Deserialize(ShellJson.Default.ShellArgs) : null;
        }
        catch (JsonException)
        {
            args = null;
        }

        var command = args?.Command?.Trim() ?? "";
        if (command.Length == 0)
            return Failed("command is missing: give the bash command to run.");
        if (StopCommand().Match(command) is { Success: true } stop)
            return await StopAsync(stop.Groups[1].Value, scope);
        if (args!.Timeout is <= 0)
            return Failed("timeout must be a number of seconds, 1 or more.");

        var (ask, reading, directory, gone) = await AskForAsync(command, scope, cancellationToken, everyCommand);
        if (ask is not null && await session.AskAsync(ask, cancellationToken) == PermissionReplies.Reject)
            return Failed("The person did not allow it, so nothing was run.");
        cancellationToken.ThrowIfCancellationRequested();
        // It runs where it was read, whatever another call did while the person was asked.
        if (!Directory.Exists(directory))
            return Failed($"{directory} was removed before this could run, so nothing was run.");
        KeepDownloads(scope, reading);

        var timeout = args.Timeout is { } seconds && seconds < _options.MaxTimeout.TotalSeconds ? TimeSpan.FromSeconds(seconds) : _options.MaxTimeout;
        var background = args.Background == true;
        // A command in the background that puts itself in the background ends at once, and what it started with it.
        if (background)
            command = TrailingAmpersand().Replace(command, "");
        var id = "sh_" + Guid.NewGuid().ToString("N")[..8];
        _secrets.Refresh();
        var marked = _secrets.Marked;
        Running running;
        lock (_admit)
        {
            if (_disposed)
                return Failed("The assistant is stopping, so nothing was run.");
            if (background && TooMany(scope) is { } full)
                return Failed(full);
            try
            {
                Directory.CreateDirectory(FolderOf(scope));
                running = new Running(
                    new ShellRecord(
                        id, scope.Plugin, scope.Subject, scope.DisplayName, scope.ConversationId, scope.ProfileHash, scope.Zone, scope.Attended,
                        command, _clock.GetUtcNow()),
                    ShellProcess.Start(id, command, directory, Path.Combine(FolderOf(scope), id + ".log"), timeout, _options.MaxOutputBytes,
                        _secrets.VariablesFor(command, directory), _secrets)) { Marked = marked, By = by };
            }
            catch (Exception ex)
            {
                return Failed($"The command could not start: {ex.Message}");
            }
            _running[id] = running;
        }

        if (background)
        {
            LeaveRunning(running);
            return Left(running, null);
        }

        var ended = running.Process.Ended;
        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var moves = Task.Delay(_options.ForegroundWait, waiting.Token);
            var told = "";
            var next = TimeSpan.FromSeconds(1);
            while (!ended.IsCompleted && !moves.IsCompleted)
            {
                await Task.WhenAny(ended, moves, Task.Delay(next, waiting.Token));
                cancellationToken.ThrowIfCancellationRequested();
                if (!ended.IsCompleted && !running.Told)
                {
                    running.Told = true;
                    TellPeople(running);
                }
                if (ended.IsCompleted || running.Process.LastLine(_secrets.Current) == told)
                    continue;

                // The command may have written the value it prints. Where reading the files again takes long, a line is told more seldom.
                var began = Stopwatch.GetTimestamp();
                if (running.Process.LastLine(_secrets.Refresh()) is { Length: > 0 } line && line != told)
                    session.Progress(told = line);
                next = TimeSpan.FromSeconds(Math.Max(1, 20 * Stopwatch.GetElapsedTime(began).TotalSeconds));
            }
            await waiting.CancelAsync();
        }
        catch (OperationCanceledException)
        {
            // The turn was stopped, and the command it waited for with it.
            running.Process.Stop();
            await ended;
            Gone(running, null);
            throw;
        }

        if (!ended.IsCompleted)
        {
            LeaveRunning(running);
            return Left(running, _options.ForegroundWait);
        }

        var (end, code) = await ended;
        Gone(running, Ended(running, end, code));
        var state = running.Process.TakeState();
        var result = ResultOf(running, end, code, state?.Pipe);
        var now = state?.Directory ?? directory;
        if (now != directory || gone is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(FolderOf(scope), "directory"), now, CancellationToken.None);
            result = result with { Text = $"{result.Text}\n{(gone is null ? "" : $"{gone} no longer exists. ")}Working directory: {now}" };
        }
        return result;
    }

    /// <summary>The folder the conversation's next command starts in, which its file tools take a relative path from.</summary>
    public string CurrentDirectory(SubagentScope scope) => DirectoryOf(scope, out _);

    /// <summary>The folder the conversation's next command starts in, when a command changed it; null while it is the host's.</summary>
    public string? ChangedDirectory(SubagentScope scope) =>
        DirectoryOf(scope, out _) is var directory && directory != _options.WorkingDirectory ? directory : null;

    /// <summary>What the conversation's commands printed, as the file tools read it; null while none has.</summary>
    public IFileMount? OutputMount(SubagentScope scope)
    {
        var folder = FolderOf(scope);
        return !Directory.Exists(folder)
            ? null
            : new TextMount(folder, "all that this conversation's commands printed, a file for each", async cancellationToken =>
            {
                var files = new List<TextFile>();
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc))
                    files.Add(file.Length > ReadableBytes
                        ? new TextFile(file.Name, null, file.Length, NotText: $"larger than read opens ({FileShape.Bytes(file.Length)}): use tail, sed -n or grep in {ShellTool.Name}")
                        : new TextFile(file.Name, await ShellOutput.WholeAsync(file.FullName, cancellationToken), file.Length));
                return files;
            });
    }

    private const long ReadableBytes = 8 * 1024 * 1024;

    // A conversation's own folder, so one conversation's file tools never list another's.
    private string FolderOf(SubagentScope scope) => FolderOf(scope.Plugin, scope.Subject, scope.ConversationId);

    private string FolderOf(string plugin, string subject, string conversationId) => Path.Combine(
        _folder, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{plugin}\n{subject}\n{conversationId}")))[..12]);

    // Where the conversation's commands start: where the last one left it, or the host's folder when that is gone.
    private string DirectoryOf(SubagentScope scope, out string? gone)
    {
        gone = null;
        var path = Path.Combine(FolderOf(scope), "directory");
        if (!File.Exists(path))
            return _options.WorkingDirectory;
        var directory = File.ReadAllText(path);
        if (Directory.Exists(directory))
            return directory;
        gone = directory;
        return _options.WorkingDirectory;
    }

    /// <summary>Whether a background command of the conversation will wake it when it ends.</summary>
    public bool WillReport(SubagentScope scope) => BackgroundOf(scope).Any(r => !r.Quiet);

    /// <summary>Whether any command runs or waits to be reported.</summary>
    internal bool Busy => !_running.IsEmpty;

    /// <summary>Stops every command of <paramref name="plugin"/>, or of one of its conversations, telling nobody.</summary>
    public void StopAll(string plugin, string? subject = null, string? conversationId = null)
    {
        foreach (var running in _running.Values.Where(r => r.Record.Plugin == plugin
                     && (conversationId is null || (r.Record.Subject == subject && r.Record.ConversationId == conversationId))))
        {
            running.Quiet = true;
            running.Process.Stop();
        }
    }

    /// <summary>Stops every command of a conversation that is erased, and removes what they printed.</summary>
    internal void Erase(string plugin, string subject, string conversationId)
    {
        StopAll(plugin, subject, conversationId);
        var folder = FolderOf(plugin, subject, conversationId);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        _downloads.Erase(DownloadsOf(plugin, subject, conversationId));
    }

    /// <summary>Ends every command as the harness ends. The background ones' records stay, so their conversations are told when it starts again.</summary>
    public void Dispose()
    {
        lock (_admit)
            _disposed = true;
        foreach (var running in _running.Values)
            running.Process.Kill();
    }

    private static string RecordOf(Running running) => Path.ChangeExtension(running.Process.Output, ".json");

    private IEnumerable<Running> BackgroundOf(SubagentScope scope) => _running.Values.Where(r =>
        r.Background && r.Record.Plugin == scope.Plugin && r.Record.Subject == scope.Subject && r.Record.ConversationId == scope.ConversationId);

    private string? TooMany(SubagentScope scope)
    {
        var mine = BackgroundOf(scope).ToList();
        return mine.Count < _options.MaxBackground
            ? null
            : $"{mine.Count} background commands are already running, which is the maximum. Stop one first:\n" + Listed(mine);
    }

    private static string Listed(IEnumerable<Running> commands) =>
        string.Join('\n', commands.Select(r => $"- {r.Record.Id}: {ShellTool.Line(r.Record.Command)}"));

    // From here the command belongs to its conversation: its end is reported there.
    private void LeaveRunning(Running running)
    {
        running.Background = true;
        File.WriteAllText(RecordOf(running), JsonSerializer.Serialize(running.Record, ShellJson.Default.ShellRecord));
        running.Told = true;
        TellPeople(running);
        _ = ReportAsync(running);
    }

    private async Task ReportAsync(Running running)
    {
        ShellCommandInfo? ended = null;
        try
        {
            var (end, code) = await running.Process.Ended;
            ended = Ended(running, end, code);
            if (_disposed)
                return;
            if (!running.Quiet && !running.Process.StoppedByCommand)
            {
                var result = ResultOf(running, end, code, running.Process.TakeState()?.Pipe);
                Tell(running.Record, end == ShellEnd.Exited ? "completed" : "stopped", $"{ShellTool.Ended(running.Record.Id)}\n{result.Text}");
            }
            File.Delete(RecordOf(running));
            File.Delete(Path.ChangeExtension(running.Process.Output, ".stopped"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The end of the background command {Id} could not be reported", running.Record.Id);
        }
        finally
        {
            Gone(running, ended);
        }
    }

    private void Tell(ShellRecord record, string state, string body) =>
        _turns.HoldInput(
            record.Plugin, record.Subject, record.DisplayName, record.Zone, record.ConversationId, "shell_" + record.Id,
            ShellTool.Report(record.Id, state, record.Command, body),
            SourceShapes.Of(
                InputSources.Shell, new SourceReport { Id = record.Id, Title = ShellTool.Line(record.Command), Text = ShellTool.ForPerson(record.Id, body) },
                record.Attended),
            record.ProfileHash, joinsRun: false);

    private async Task<ToolResultPost> StopAsync(string id, SubagentScope scope)
    {
        var mine = BackgroundOf(scope).ToList();
        if (mine.FirstOrDefault(r => r.Record.Id == id) is not { } running)
            return Failed(mine.Count == 0
                ? $"{id} is not running. Its result was already sent to you."
                : $"{id} is not running. These are:\n" + Listed(mine));

        running.Quiet = true;
        running.Process.Stop();
        await running.Process.Ended;
        return new ToolResultPost
        {
            Text = $"Stopped {id}. Its output:\n{Shown(running.Process.Output)}",
            Outcome = "stopped",
        };
    }

    private ToolResultPost Left(Running running, TimeSpan? waited) => new()
    {
        Text = ShellTool.Running(running.Record.Id, running.Process.Output, waited),
        Card = JsonSerializer.SerializeToElement(InfoOf(running), AgentContractsJsonContext.Default.ShellCommandInfo),
        Outcome = "running in the background",
    };

    // A command that failed or was stopped is an answer and no failure of the tool: it ran, and what it changed stands.
    private ToolResultPost ResultOf(Running running, ShellEnd end, int code, IReadOnlyList<int>? pipe)
    {
        var ran = ShellTool.Length(running.Process.Elapsed);
        var time = ShellTool.Words(running.Process.Elapsed);
        var how = end switch
        {
            ShellEnd.TimedOut => $"Stopped after {time}, its time limit. Anything it did before that remains.",
            ShellEnd.TooMuchOutput => $"Stopped after {time}: it printed more than {_options.MaxOutputBytes / (1024 * 1024)} MB. Anything it did before that remains.",
            ShellEnd.Stopped when running.StoppedByPerson => $"The person stopped it after {time}. Anything it did before that remains.",
            ShellEnd.Stopped => $"Stopped after {time}. Anything it did before that remains.",
            _ => ShellExit.Line(running.Record.Command, code, pipe),
        };
        // What is shown is read with the project's files as they are now, and so are the marks in them.
        var text = $"{Shown(running.Process.Output)}\n{how}";
        if (_secrets.Marked.Except(running.Marked).ToList() is { Count: > 0 } written)
            text += "\n" + ShellTool.Marked(written);
        return new ToolResultPost
        {
            Text = text,
            Outcome = end == ShellEnd.Exited ? $"exit {code}, {ran}" : running.StoppedByPerson ? $"stopped by you after {ran}" : $"stopped after {ran}",
        };
    }

    private string Shown(string path)
    {
        // Read again first: the command may have written a value of its own into the project's files.
        var text = ShellOutput.Read(path, _options.ResultChars, _secrets.Refresh()).TrimEnd();
        return text.Length == 0 ? "(no output)" : FileShape.Quoted("command output", text);
    }

    [GeneratedRegex(@"^(?:stop|kill)\s+(sh_[0-9a-f]{8})$")]
    private static partial Regex StopCommand();

    [GeneratedRegex(@"(?<![&>])\s*&\s*$")]
    private static partial Regex TrailingAmpersand();

    private static ToolResultPost Failed(string message) => new() { Text = message, IsError = true };
}
