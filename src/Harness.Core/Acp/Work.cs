using System.Text;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// What runs in a session beside its turn's own steps: its commands, each a terminal, and what it watches, each a tool call
/// that lasts as long as the watch.
/// </summary>
internal sealed class Work(IPersonHarness harness, Connection client, string sessionId, Action changed, CancellationToken stopping)
{
    // How often a command that runs is asked for what it printed.
    private static readonly TimeSpan Reads = TimeSpan.FromMilliseconds(500);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Command> _commands = [];
    private readonly Dictionary<string, string> _watches = [];

    // The commands that were shown to their end: the harness goes on listing those of the background.
    private readonly HashSet<string> _done = [];

    // The calls the client was shown, and the commands calls run, both by their turn and the harness's id.
    private readonly Dictionary<(string? Turn, string? Call), string> _calls = [];
    private readonly Dictionary<(string? Turn, string? Call), string> _terminals = [];
    private CancellationTokenSource? _following;
    private ShellUpdatedEvent? _early;
    private MonitorsUpdatedEvent? _earlyWatches;

    private sealed class Command(ShellCommandInfo info)
    {
        public ShellCommandInfo Info { get; set; } = info;
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopping { get; set; }
        public Task Followed { get; set; } = Task.CompletedTask;
    }

    /// <summary>What runs in the background, for the session's state.</summary>
    public IReadOnlyList<BackgroundWork> Background
    {
        get
        {
            lock (_gate)
                return
                [
                    .. _commands.Values.Where(c => c.Info.Background).Select(c => new BackgroundWork("terminal", TerminalId: c.Info.Id)),
                    .. _watches.Values.Select(call => new BackgroundWork("tool_call", ToolCallId: call)),
                ];
        }
    }

    // ---- opening and closing ------------------------------------------------------------------

    /// <summary>Begins to tell of the work: of what runs now, and of what the events tell from now on.</summary>
    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        var commands = await harness.CommandsOfAsync(sessionId, cancellationToken);
        var watches = await harness.MonitorsAsync(sessionId, cancellationToken);
        lock (_gate)
        {
            _following = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            foreach (var ended in commands.Where(c => c.EndedAt is not null))
                _done.Add(ended.Id);
            TakeCommands(_early?.Commands ?? commands);
            TakeWatches(_earlyWatches?.Monitors ?? watches);
        }
    }

    /// <summary>Tells of the work no more. The work itself goes on, as the conversation does.</summary>
    public async Task CloseAsync()
    {
        List<Task> followed;
        lock (_gate)
        {
            _following?.Cancel();
            _following = null;
            (_early, _earlyWatches) = (null, null);
            followed = [.. _commands.Values.Select(c => c.Followed)];
            _commands.Clear();
            _watches.Clear();
            _done.Clear();
            _calls.Clear();
            _terminals.Clear();
        }

        await Task.WhenAll(followed);
    }

    // ---- what the events tell -----------------------------------------------------------------

    public void Take(ShellUpdatedEvent updated)
    {
        lock (_gate)
            if (_following is null)
            {
                _early = updated;
                return;
            }
            else if (!TakeCommands(updated.Commands))
                return;
        changed();
    }

    public void Take(MonitorsUpdatedEvent updated)
    {
        lock (_gate)
            if (_following is null)
            {
                _earlyWatches = updated;
                return;
            }
            else if (!TakeWatches(updated.Monitors))
                return;
        changed();
    }

    // Answers whether the background holds something more.
    private bool TakeCommands(IReadOnlyList<ShellCommandInfo> commands)
    {
        var more = false;
        foreach (var info in commands.Where(c => !_done.Contains(c.Id)))
        {
            if (!_commands.TryGetValue(info.Id, out var command))
            {
                _commands[info.Id] = command = new Command(info);
                _terminals[(info.TurnId, info.CallId)] = info.Id;
                Tell(new TerminalUpdate(info.Id, info.Command, Capabilities: info.EndedAt is null ? WorkCapabilities.Stoppable : null));
                if (_calls.TryGetValue((info.TurnId, info.CallId), out var call))
                    Tell(new ToolCallUpdate(call, Content: [new ToolTerminal(info.Id)]));
                var following = _following!.Token;
                command.Followed = Task.Run(() => FollowAsync(command, following), CancellationToken.None);
                more |= info.Background;
            }
            else
                more |= info.Background && !command.Info.Background;

            command.Info = info;
            if (info.EndedAt is not null)
                command.Ended.TrySetResult();
        }

        // One that is not told of any more has ended, and nothing says how.
        foreach (var gone in _commands.Values.Where(c => commands.All(i => i.Id != c.Info.Id)))
            gone.Ended.TrySetResult();
        return more;
    }

    private bool TakeWatches(IReadOnlyList<MonitorInfo> monitors)
    {
        var told = false;
        foreach (var monitor in monitors)
        {
            var call = $"monitor/{monitor.Id}";
            if (monitor.EndedAt is null && _watches.TryAdd(monitor.Id, call))
            {
                Tell(new ToolCallUpdate(
                    call, "monitor", monitor.Description, "other", ToolStatus.InProgress, [new ToolText(new TextBlock(monitor.When ?? monitor.Watches))],
                    Capabilities: WorkCapabilities.Stoppable));
                told = true;
            }
            else if (monitor.EndedAt is not null && _watches.Remove(monitor.Id))
            {
                var stopped = monitor.EndedBecause?.StartsWith("stopped", StringComparison.Ordinal) == true;
                Tell(new ToolCallUpdate(call, Status: stopped ? ToolStatus.Cancelled : ToolStatus.Completed, Capabilities: WorkCapabilities.None));
                told = true;
            }
        }

        return told;
    }

    // ---- a command ----------------------------------------------------------------------------

    private async Task FollowAsync(Command command, CancellationToken following)
    {
        long after = 0;
        try
        {
            while (true)
            {
                // Asked before the read, so the last read is one that began after its end.
                var ended = command.Ended.Task.IsCompleted;
                try
                {
                    if (await harness.OutputAsync(sessionId, command.Info.Id, after, following) is { } part)
                    {
                        after = part.Next;
                        var text = part.Skipped > 0 ? $"[{part.Skipped} lines left out]\n{part.Text}" : part.Text;
                        if (text.Length > 0)
                            Tell(new TerminalOutputChunk(command.Info.Id, Convert.ToBase64String(Encoding.UTF8.GetBytes(text))));
                    }
                }
                catch (RefusedException ex)
                {
                    client.Logger.LogWarning("A command's output was not read: {Why}", ex.Message);
                }

                if (ended)
                    break;
                await Task.WhenAny(command.Ended.Task, Task.Delay(Reads, following));
                following.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            if (following.IsCancellationRequested)
                return;
            _done.Add(command.Info.Id);
            _commands.Remove(command.Info.Id);
            Tell(new TerminalUpdate(command.Info.Id, ExitStatus: new TerminalExit(command.Info.ExitCode), Capabilities: WorkCapabilities.None));
        }

        if (command.Info.Background)
            changed();
    }

    /// <summary>Shows a tool call, with the command it runs once there is one.</summary>
    /// <param name="turnId">The turn it is of.</param>
    /// <param name="callId">Its id at the harness.</param>
    /// <param name="shown">What to tell of it, given its terminal when it has one.</param>
    public void Call(string turnId, string callId, Func<ToolTerminal?, ToolCallUpdate> shown)
    {
        lock (_gate)
        {
            var update = shown(_terminals.TryGetValue((turnId, callId), out var terminal) ? new ToolTerminal(terminal) : null);
            _calls[(turnId, callId)] = update.ToolCallId;
            Tell(update);
        }
    }

    private void Tell(SessionUpdate update) => client.Tell(sessionId, update);

    // ---- stopping -----------------------------------------------------------------------------

    /// <summary>Stops a command that runs.</summary>
    /// <exception cref="RpcException">None of that id runs, or it is being stopped.</exception>
    public async Task StopCommandAsync(string? id)
    {
        lock (_gate)
        {
            if (!_commands.TryGetValue(id ?? "", out var command) || command.Stopping || command.Ended.Task.IsCompleted)
                throw RpcException.InvalidParams("No such command runs.");
            command.Stopping = true;
        }

        if (!await harness.StopCommandAsync(sessionId, id!, stopping))
            throw RpcException.InvalidParams("The command has ended.");
    }

    /// <summary>Ends a watch.</summary>
    /// <exception cref="RpcException">The call is none, or one that cannot be stopped.</exception>
    public async Task StopWatchAsync(string? callId)
    {
        string? monitor;
        lock (_gate)
            monitor = _watches.FirstOrDefault(w => w.Value == callId).Key;
        if (monitor is null || !await harness.StopMonitorAsync(monitor, stopping))
            throw RpcException.InvalidParams("There is no such call that can be stopped.");
    }
}
