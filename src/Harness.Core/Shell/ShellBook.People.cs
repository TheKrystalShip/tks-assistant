using System.Collections.Concurrent;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;

namespace TheKrystalShip.Harness.Shell;

/// <summary>What a person sees of the commands, and how they stop one.</summary>
internal sealed partial class ShellBook
{
    // The background commands that ended are listed so long as this harness runs, the latest of all conversations.
    private const int MostEnded = 200;

    private readonly ConcurrentQueue<(ShellRecord Record, ShellCommandInfo Info)> _ended = new();

    // What the person stopped in the background, by conversation, until a turn of it is told.
    private readonly ConcurrentQueue<ShellRecord> _stopped = new();

    /// <summary>The commands that run in a conversation, oldest first, then those of its background that ended while this harness runs.</summary>
    public ShellCommandList Of(string plugin, string subject, string conversationId)
    {
        bool Its(ShellRecord record) => record.Plugin == plugin && record.Subject == subject && record.ConversationId == conversationId;
        return new ShellCommandList
        {
            Commands =
            [
                .. _running.Values.Where(r => r.Told && Its(r.Record)).OrderBy(r => r.Record.StartedAt).Select(InfoOf),
                .. _ended.Where(e => Its(e.Record)).Select(e => e.Info),
            ],
        };
    }

    /// <summary>What a command of the conversation printed after <paramref name="after"/>; null when it printed nothing that is kept.</summary>
    public ShellOutputPart? OutputOf(string plugin, string subject, string conversationId, string id, long after)
    {
        if (!CommandId().IsMatch(id))
            return null;

        // Asked before the file is read, so that what it prints at its end is never left for a request that does not come.
        var runs = _running.TryGetValue(id, out var running) && !running.Process.Ended.IsCompleted;
        var path = Path.Combine(FolderOf(plugin, subject, conversationId), id + ".log");
        return File.Exists(path)
            ? ShellOutput.Part(path, after, runs, _secrets.Refresh())
            : runs && running!.Process.Output == path ? new ShellOutputPart { Running = true } : null;
    }

    /// <summary>The person stops a command. The assistant is told: of one it waits for in its result, of another at its next turn.</summary>
    /// <returns>False when none of that id runs in the conversation.</returns>
    public async Task<bool> StopByPersonAsync(string plugin, string subject, string conversationId, string id)
    {
        if (!_running.TryGetValue(id, out var running) || running.Process.Ended.IsCompleted
            || running.Record is not { } record || record.Plugin != plugin || record.Subject != subject || record.ConversationId != conversationId)
            return false;

        running.StoppedByPerson = true;
        if (running.Background)
        {
            running.Quiet = true;
            _stopped.Enqueue(record);
        }

        running.Process.Stop();
        await running.Process.Ended;
        return true;
    }

    /// <summary>What the person stopped in the conversation's background since a turn of it was last told, a line each.</summary>
    public IReadOnlyList<string> TakeStopped(SubagentScope scope)
    {
        var lines = new List<string>();
        for (var left = _stopped.Count; left > 0 && _stopped.TryDequeue(out var record); left--)
        {
            if (record.Plugin == scope.Plugin && record.Subject == scope.Subject && record.ConversationId == scope.ConversationId)
                lines.Add($"The person stopped the background command {record.Id}: {ShellTool.Line(record.Command)}");
            else
                _stopped.Enqueue(record);
        }

        return lines;
    }

    private static ShellCommandInfo InfoOf(Running running) => new()
    {
        Id = running.Record.Id,
        Command = running.Record.Command,
        TurnId = running.By.Turn,
        CallId = running.By.Call,
        Background = running.Background,
        StartedAt = running.Record.StartedAt,
    };

    private ShellCommandInfo Ended(Running running, ShellEnd end, int code) => InfoOf(running) with
    {
        EndedAt = _clock.GetUtcNow(),
        End = end switch
        {
            ShellEnd.Exited => ShellEnds.Exited,
            ShellEnd.TimedOut => ShellEnds.TimedOut,
            ShellEnd.TooMuchOutput => ShellEnds.TooMuchOutput,
            _ => running.StoppedByPerson ? ShellEnds.StoppedByThePerson : ShellEnds.Stopped,
        },
        ExitCode = end == ShellEnd.Exited ? code : null,
    };

    // The command runs no more. One of the background stays in the list, with how it ended.
    private void Gone(Running running, ShellCommandInfo? ended)
    {
        if (ended is { Background: true })
        {
            _ended.Enqueue((running.Record, ended));
            while (_ended.Count > MostEnded)
                _ended.TryDequeue(out _);
        }

        _running.TryRemove(running.Record.Id, out _);
        if (running.Told)
            TellPeople(running, ended is { Background: false } ? ended : null);
    }

    // The end of one the assistant waited for is told once: its call's result keeps it.
    private void TellPeople(Running running, ShellCommandInfo? ended = null)
    {
        var record = running.Record;
        _people.Publish(record.Plugin, record.Subject, new ShellUpdatedEvent
        {
            ConversationId = record.ConversationId,
            Commands = [.. Of(record.Plugin, record.Subject, record.ConversationId).Commands, .. ended is null ? [] : (ShellCommandInfo[])[ended]],
        });
    }

    [System.Text.RegularExpressions.GeneratedRegex("^sh_[0-9a-f]{8}$")]
    private static partial System.Text.RegularExpressions.Regex CommandId();
}
