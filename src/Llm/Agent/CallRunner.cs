using System.Diagnostics;
using System.Text.Json;

using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// One call's raw output and how long the dispatch took. <c>Output</c> is what the model reads
/// (<see cref="ToolOutput.Summary"/>), <c>Stopped</c> says that a hook kept the call from running, and the rest is the
/// <see cref="ToolOutput"/>'s own.
/// </summary>
internal readonly record struct ToolExecution(
    string Output, long DurationMs, JsonElement? Data = null, bool IsError = false, bool Terminate = false,
    PendingConfirmation? Pending = null, bool EndsTurn = false, string? Outcome = null,
    ToolQuestion? Question = null, IReadOnlyList<LlmImage>? Images = null, ToolPermission? Permission = null,
    bool Repeat = false, bool Interrupts = false, bool Closes = false, bool Refused = false, LoadedSkill? Skill = null,
    bool Stopped = false, HookRun? StoppedBy = null);

/// <summary>
/// Runs the calls of one turn, and says of each what a surface is told and what the record keeps. Every
/// <see cref="ITurnRunner"/> runs its calls through it, so what guards a call holds whatever made it: the turn's hooks,
/// and the host's own rules behind <see cref="AgentTurn.Dispatcher"/>.
/// </summary>
/// <remarks>A call comes here prepared (<see cref="ToolCallRepair.Prepare"/>): one with a refusal is answered with it and never runs.</remarks>
internal sealed class CallRunner(AgentTurn turn, HookRunner hooks, IToolDispatcher dispatcher, IFileMount results, string cutCallNote)
{
    /// <summary>What the call waits for before it is announced and run (<see cref="AgentTurn.Holds"/>); null when it goes at once.</summary>
    public Task? HoldOf(PreparedCall prepared) =>
        prepared.Refusal is null && turn.Holds?.Invoke(prepared.Call.Name.Name) is { IsCompleted: false } hold ? hold : null;

    /// <summary>The call as it is told before it runs: its title, filled from the arguments, and its class.</summary>
    public static AgentEvent Started(PreparedCall prepared) => AgentEvent.ToolStart(
        prepared.Call.Name, prepared.Call.Arguments, prepared.Call.Id, TitleOf(prepared), prepared.Tool?.Kind);

    /// <summary>The call as it is told once it has come to something. The card rides the event untouched to the surface.</summary>
    public static AgentEvent Ended(PreparedCall prepared, ToolExecution ran) => AgentEvent.ToolResult(
        prepared.Call.Name, ran.Output, prepared.Call.Id, ran.Data, ran.IsError, ran.DurationMs, ran.Pending, ran.Outcome, prepared.Call.Arguments,
        ran.Permission?.Reply == ToolPermission.Here) with { StoppedBy = ran.StoppedBy, ToolRefused = ran.Refused };

    /// <summary>
    /// The call as it is recorded, of the turn's round <paramref name="round"/>. <paramref name="read"/> is what the model read of the
    /// result, cut to <paramref name="limit"/> and with what was noted under it. The card is not replayed to the model, and is kept so
    /// that a surface can draw the call again from history.
    /// </summary>
    public static RecordedToolCall Recorded(PreparedCall prepared, ToolExecution ran, string read, int limit, int round) => new(
        prepared.Call.Name, prepared.Call.Arguments, ran.Output, ran.DurationMs, ran.Data,
        ran.IsError, ran.Pending, TitleOf(prepared), prepared.Tool?.Kind, ran.Outcome,
        ran.Question, prepared.Call.Id, read == ran.Output ? null : read, limit, ran.Permission, round,
        prepared.Sent?.Arguments) { Skill = ran.Skill, Refused = ran.Refused };

    private static string? TitleOf(PreparedCall prepared) => ToolTitle.Fill(prepared.Tool?.Title, prepared.Call.Arguments);

    /// <summary>What the model is shown of the result: cut to the tool's limit, or to <paramref name="limit"/> where it has none.</summary>
    public (string Read, int Limit) Shown(PreparedCall prepared, ToolExecution ran, int limit)
    {
        var most = prepared.Tool?.ResultLimit ?? limit;
        return (ToolResultText.Truncate(ran.Output, most, prepared.Call.Id!, ToolResultText.Reads(turn.Tools)), most);
    }

    /// <summary>
    /// <paramref name="read"/> with what the hooks note under it and the skill the call loaded, which come after every cut so that they are read
    /// whole. A call a hook stopped has nothing for the hooks to look at.
    /// </summary>
    public async Task<string> NotedAsync(PreparedCall prepared, ToolExecution ran, string read, CancellationToken cancellationToken)
    {
        if (prepared.Refusal is null && !ran.Stopped && !ran.Interrupts && hooks.Fault is null
            && await hooks.AfterCallAsync(new HookCall(prepared.Call, prepared.Tool), new HookResult(ran.Output, ran.IsError), cancellationToken) is { } noted)
            read += "\n\n" + noted;
        return ran.Skill is { } loaded ? read + "\n\n" + loaded.Text : read;
    }

    /// <summary>Runs the calls beside each other; the answers stand in the order of the calls.</summary>
    public Task<ToolExecution[]> RunAsync(IReadOnlyList<PreparedCall> calls, int round, CancellationToken cancellationToken) =>
        Task.WhenAll(calls.Select(call => RunAsync(call, round, cancellationToken)));

    /// <summary>Runs one call.</summary>
    public async Task<ToolExecution> RunAsync(PreparedCall prepared, int round, CancellationToken cancellationToken)
    {
        var call = prepared.Call;
        if (prepared.Refusal is not null)
            return new ToolExecution(prepared.Refusal, 0, IsError: true);

        if (await hooks.BeforeCallAsync(new HookCall(call, prepared.Tool), round, cancellationToken) is { } stopped)
        {
            turn.CallStopped?.Invoke(call.Name.Name, stopped.Held);
            return new ToolExecution(ToolOutput.Failure(stopped.Text).Summary, 0, IsError: true, Refused: true, Stopped: true, StoppedBy: stopped.Run);
        }

        // The loop keeps the todo list, so it answers todowrite itself.
        if (call.Name.Name == TodoWriteTool.Name)
        {
            var answer = TodoWriteTool.Write(call, out _);
            return new ToolExecution(answer.Summary, 0, answer.Data, answer.IsError, Outcome: answer.Outcome);
        }

        var started = Stopwatch.GetTimestamp();
        // The loop holds the turn's results whole, so it answers their mount; a host's own mounts stand beside it.
        var output = !FileTools.Handles(call.Name.Name) ? await dispatcher.ExecuteAsync(call, cancellationToken)
            : turn.Files is not { } files ? await FileTools.ExecuteAsync(call, [results], cancellationToken)
            : await files.ExecuteAsync(call, results, cancellationToken);
        return new ToolExecution(
            output.Interrupts ? cutCallNote : output.Summary,
            output.DurationMs ?? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            output.Data, output.IsError, output.Terminate, Pending: output.Pending, EndsTurn: output.EndsTurn,
            Outcome: output.Outcome, Question: output.Question, Images: output.Images, Permission: output.Permission,
            Repeat: output.Repeat, Interrupts: output.Interrupts, Closes: output.Closes, Refused: output.Refused,
            Skill: output.Skill);
    }
}
