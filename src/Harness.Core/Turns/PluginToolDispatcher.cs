using TheKrystalShip.Agent.Contracts;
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
/// On a profile whose <c>toolTimeout</c> is <c>interrupt</c>, a timed-out call is returned as an interrupting output
/// (<see cref="ToolOutput.Interrupts"/>), which ends the turn as interrupted instead of going on with the model.
/// </para>
/// <para>
/// A cancelled turn abandons its waiting calls by throwing, as a dispatcher does for a cancellation.
/// </para>
/// </remarks>
internal sealed class PluginToolDispatcher(
    HarnessTurn turn, BaseToolHost baseTools, TimeSpan defaultTimeout, ToolResume? resume = null) : IToolDispatcher
{
    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        if (BaseToolHost.Handles(call.Name))
            return await baseTools.ExecuteAsync(call, cancellationToken);

        var timeout = turn.Profile.TimeoutSecondsOf(call.Name.Name) is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : defaultTimeout;
        var delivers = resume is not null && call.Id == resume.CallId ? resume : null;
        var pending = turn.OpenCall(call.Id ?? Guid.NewGuid().ToString("N"), call.Name.Name, call.Arguments, timeout, delivers);
        var interrupts = turn.Profile.Profile.ToolTimeout == ToolTimeouts.Interrupt;

        try
        {
            var output = await WaitAsync(pending, cancellationToken, interrupts);
            return delivers is null ? output : Delivered(call, delivers, output);
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
    }

    // What the model reads of a call that delivered the person's answers: the answers, then what the tool
    // returned. A tool that asks again keeps its new question as the result.
    private static ToolOutput Delivered(LlmToolCall call, ToolResume resume, ToolOutput output)
    {
        if (output.Question is { Asks: true } asked)
            return output with { Question = asked with { Answers = true } };

        return output with
        {
            Summary = ToolQuestion.AnsweredText(call.Name.Name, AnswerText.Of("", resume.Answers), output.Summary),
            Question = new ToolQuestion(Answers: true),
        };
    }

    /// <summary>
    /// Asks the plugin whether the turn's work needs verifying (<c>verify.called</c>) and waits for its answer
    /// within the default tool timeout: the note it sends, or null for none, a failed answer or none in time.
    /// </summary>
    public async Task<string?> VerifyAsync(TurnVerification asked, CancellationToken cancellationToken)
    {
        var pending = turn.OpenVerify(asked, defaultTimeout);
        try
        {
            var output = await WaitAsync(pending, cancellationToken, interrupts: false);
            return output.IsError || string.IsNullOrWhiteSpace(output.Summary) ? null : output.Summary.Trim();
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
    }

    private async Task<ToolOutput> WaitAsync(ToolCall pending, CancellationToken cancellationToken, bool interrupts)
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
            isError: true, pending: null), IsError: true, Interrupts: interrupts);
    }
}
