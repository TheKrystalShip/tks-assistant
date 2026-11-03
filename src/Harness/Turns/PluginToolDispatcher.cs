using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// Runs a turn's tool calls: the harness's own tools in this process, and every other tool by sending
/// the call to the plugin on the turn's stream and waiting for its answer.
/// </summary>
/// <remarks>
/// <para>
/// A call to a plugin's tool is a <c>tool.called</c> frame; the plugin runs the tool and posts the
/// result. The wait is idle-based: it ends when the call has had neither an answer nor a progress report
/// for the tool's timeout (the profile's <c>timeoutSeconds</c> for the tool, or the harness default), and
/// the model is then given an error result. A plugin that answers late is told the call is closed.
/// </para>
/// <para>
/// A cancelled turn abandons its waiting calls by throwing, as a dispatcher does for a cancellation.
/// </para>
/// </remarks>
internal sealed class PluginToolDispatcher(
    HarnessTurn turn, BaseToolHost baseTools, TimeSpan defaultTimeout) : IToolDispatcher
{
    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        if (BaseToolHost.Handles(call.Name))
            return await baseTools.ExecuteAsync(call, cancellationToken);

        var timeout = turn.Profile.TimeoutSecondsOf(call.Name.Name) is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : defaultTimeout;
        var pending = turn.OpenCall(call.Id ?? Guid.NewGuid().ToString("N"), call.Name.Name, call.Arguments, timeout);

        try
        {
            return await WaitAsync(pending, cancellationToken);
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
    }

    private async Task<ToolOutput> WaitAsync(ToolCall pending, CancellationToken cancellationToken)
    {
        while (true)
        {
            var remaining = pending.Timeout - TimeSpan.FromMilliseconds(pending.IdleMs);
            if (remaining <= TimeSpan.Zero)
                break;

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var elapsed = Task.Delay(remaining, waiting.Token);
            var done = await Task.WhenAny(pending.Result.Task, elapsed);
            await waiting.CancelAsync();
            if (done == pending.Result.Task)
                return await pending.Result.Task;

            cancellationToken.ThrowIfCancellationRequested();
        }

        // An answer that landed as the clock ran out wins; otherwise the call is closed so a later answer is refused.
        if (!turn.TryTimeout(pending))
            return await pending.Result.Task;

        return new ToolOutput(ToolHeadline.Lead(
            $"Error: The {pending.Tool} tool did not answer within {Math.Max(1, (int)pending.Timeout.TotalSeconds)} seconds, "
            + "so the call was abandoned. Tell the user it did not respond, or try something else.",
            isError: true, pending: null), IsError: true);
    }
}
