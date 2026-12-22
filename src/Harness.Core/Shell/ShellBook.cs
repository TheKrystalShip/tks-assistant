using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// Runs the <c>shell</c> tool's commands. A command its call waits for ends with the turn; one in the background belongs to
/// its conversation and, when it ends, puts a report in that conversation's inbox, which wakes it when no turn runs. What a
/// command prints is a file in the state directory's <c>shell</c> folder.
/// </summary>
internal sealed partial class ShellBook : IDisposable
{
    private readonly ShellOptions _options;
    private readonly TurnManager _turns;
    private readonly TimeProvider _clock;
    private readonly ILogger<ShellBook> _logger;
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
        public volatile bool Quiet;
    }

    public ShellBook(
        IOptions<HarnessOptions> options, HarnessState state, TurnManager turns, TimeProvider clock, ILogger<ShellBook> logger)
    {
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

        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllText(path), ShellJson.Default.ShellRecord) is { } record)
                    Tell(record, "cut-off", "The assistant's service stopped while this command ran, and the command with it. What it had printed:\n"
                        + Shown(OutputOf(record.Id)));
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The record of a background command could not be read: {Path}", path);
            }
        }

        var before = DateTime.UtcNow - _options.KeepOutput;
        foreach (var old in new DirectoryInfo(_folder).EnumerateFiles("*.log").Where(f => f.LastWriteTimeUtc < before))
            old.Delete();
    }

    /// <summary>Runs a call of <c>shell</c> for the conversation in <paramref name="scope"/>.</summary>
    public async Task<ToolResultPost> RunAsync(
        LlmToolCall call, SubagentScope scope, IAgentCallSession session, CancellationToken cancellationToken)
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
        var stop = args?.Stop?.Trim() ?? "";
        // An id is never a program's, so stopping one written as a command is the stop it means.
        if (StopAsCommand().Match(command) is { Success: true } written)
            (command, stop) = ("", written.Groups[1].Value);
        if (command.Length == 0)
            return stop.Length > 0 ? await StopAsync(stop, scope) : Failed("command is required: the command line to run.");
        if (args!.Timeout is <= 0)
            return Failed("timeout is a number of seconds, 1 or more.");

        if (_options.Ask && await session.AskAsync(AskFor(command), cancellationToken) == PermissionReplies.Reject)
            return Failed("The person did not allow it, so nothing was run.");
        cancellationToken.ThrowIfCancellationRequested();

        var timeout = args.Timeout is { } seconds && seconds < _options.MaxTimeout.TotalSeconds ? TimeSpan.FromSeconds(seconds) : _options.MaxTimeout;
        var background = args.Background == true;
        var id = "sh_" + Guid.NewGuid().ToString("N")[..8];
        Running running;
        lock (_admit)
        {
            if (_disposed)
                return Failed("The assistant is stopping, so nothing was run.");
            if (background && TooMany(scope) is { } full)
                return Failed(full);
            try
            {
                Directory.CreateDirectory(_folder);
                running = new Running(
                    new ShellRecord(
                        id, scope.Plugin, scope.Subject, scope.DisplayName, scope.ConversationId, scope.ProfileHash, scope.Zone, scope.Attended,
                        command, _clock.GetUtcNow()),
                    ShellProcess.Start(id, command, _options.WorkingDirectory, OutputOf(id), timeout, _options.MaxOutputBytes));
            }
            catch (Exception ex)
            {
                return Failed($"The command could not be started: {ex.Message}");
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
            while (!ended.IsCompleted && !moves.IsCompleted)
            {
                await Task.WhenAny(ended, moves, Task.Delay(TimeSpan.FromSeconds(1), waiting.Token));
                cancellationToken.ThrowIfCancellationRequested();
                if (!ended.IsCompleted && running.Process.LastLine is { Length: > 0 } line && line != told)
                    session.Progress(told = line);
            }
            await waiting.CancelAsync();
        }
        catch (OperationCanceledException)
        {
            // The turn was stopped, and the command it waited for with it.
            running.Process.Stop();
            await ended;
            _running.TryRemove(id, out _);
            throw;
        }

        if (!ended.IsCompleted)
        {
            LeaveRunning(running);
            return Left(running, _options.ForegroundWait);
        }

        _running.TryRemove(id, out _);
        var (end, code) = await ended;
        return ResultOf(running, end, code);
    }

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

    /// <summary>Ends every command as the harness ends. The background ones' records stay, so their conversations are told when it starts again.</summary>
    public void Dispose()
    {
        lock (_admit)
            _disposed = true;
        foreach (var running in _running.Values)
            running.Process.Kill();
    }

    private string OutputOf(string id) => Path.Combine(_folder, id + ".log");

    private string RecordOf(string id) => Path.Combine(_folder, id + ".json");

    private static PermissionAskPost AskFor(string command) => new()
    {
        Permission = ShellTool.Name,
        Patterns = [command],
        // "Always" saves this command alone. A rule reads * and ? as wildcards, so one that holds them can be allowed only once.
        Always = command.AsSpan().IndexOfAny('*', '?') >= 0 ? [] : null,
        Title = $"Run {ShellTool.Line(command)}",
        Summary = command,
    };

    private IEnumerable<Running> BackgroundOf(SubagentScope scope) => _running.Values.Where(r =>
        r.Background && r.Record.Plugin == scope.Plugin && r.Record.Subject == scope.Subject && r.Record.ConversationId == scope.ConversationId);

    private string? TooMany(SubagentScope scope)
    {
        var mine = BackgroundOf(scope).ToList();
        return mine.Count < _options.MaxBackground
            ? null
            : $"{mine.Count} commands already run in the background, which is the most. Stop one first:\n" + Listed(mine);
    }

    private static string Listed(IEnumerable<Running> commands) =>
        string.Join('\n', commands.Select(r => $"- {r.Record.Id}: {ShellTool.Line(r.Record.Command)}"));

    // From here the command belongs to its conversation: its end is reported there.
    private void LeaveRunning(Running running)
    {
        running.Background = true;
        File.WriteAllText(RecordOf(running.Record.Id), JsonSerializer.Serialize(running.Record, ShellJson.Default.ShellRecord));
        _ = ReportAsync(running);
    }

    private async Task ReportAsync(Running running)
    {
        try
        {
            var (end, code) = await running.Process.Ended;
            if (_disposed)
                return;
            if (!running.Quiet)
            {
                var result = ResultOf(running, end, code);
                Tell(running.Record, end == ShellEnd.Exited ? "completed" : "stopped", result.Text);
            }
            File.Delete(RecordOf(running.Record.Id));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The end of the background command {Id} could not be reported", running.Record.Id);
        }
        finally
        {
            _running.TryRemove(running.Record.Id, out _);
        }
    }

    private void Tell(ShellRecord record, string state, string body) =>
        _turns.HoldInput(
            record.Plugin, record.Subject, record.DisplayName, record.Zone, record.ConversationId, "shell_" + record.Id,
            ShellTool.Report(record.Id, state, record.Command, body),
            new InputSource { Kind = InputSources.Shell, Id = record.Id, Title = ShellTool.Line(record.Command), Attended = record.Attended, Text = body },
            record.ProfileHash, joinsRun: false);

    private async Task<ToolResultPost> StopAsync(string id, SubagentScope scope)
    {
        var mine = BackgroundOf(scope).ToList();
        if (mine.FirstOrDefault(r => r.Record.Id == id) is not { } running)
            return Failed(mine.Count == 0
                ? $"No command {id} runs in the background: it has ended, and its report says how."
                : $"No command {id} runs in the background. These do:\n" + Listed(mine));

        running.Quiet = true;
        running.Process.Stop();
        await running.Process.Ended;
        return new ToolResultPost
        {
            Text = $"Stopped {id}. What it had printed:\n{Shown(running.Process.Output)}",
            Outcome = "stopped",
        };
    }

    private ToolResultPost Left(Running running, TimeSpan? waited) => new()
    {
        Text = ShellTool.Running(running.Record.Id, running.Process.Output, waited),
        Outcome = "running in the background",
    };

    // A command that failed is an answer and no failure of the tool: what it changed before it failed stands.
    private ToolResultPost ResultOf(Running running, ShellEnd end, int code)
    {
        var ran = ShellTool.Length(running.Process.Elapsed);
        var how = end switch
        {
            ShellEnd.TimedOut => $"Stopped: its time ran out after {ran}. What it had done by then stands.",
            ShellEnd.TooMuchOutput => $"Stopped after {ran}: it printed more than a command may ({_options.MaxOutputBytes / (1024 * 1024)} MB).",
            ShellEnd.Stopped => $"Stopped after {ran}.",
            _ => $"Exit code: {code}",
        };
        return new ToolResultPost
        {
            Text = $"{Shown(running.Process.Output)}\n{how}",
            Outcome = end == ShellEnd.Exited ? $"exit {code}, {ran}" : $"stopped after {ran}",
            IsError = end != ShellEnd.Exited,
        };
    }

    private string Shown(string path)
    {
        var text = ShellOutput.Read(path, _options.ResultChars).TrimEnd();
        return text.Length == 0 ? "(no output)" : FileShape.Quoted("command output", text);
    }

    [GeneratedRegex(@"^(?:stop|kill)\s+(sh_[0-9a-f]{8})$")]
    private static partial Regex StopAsCommand();

    private static ToolResultPost Failed(string message) => new() { Text = "Error: " + message, IsError = true };
}
