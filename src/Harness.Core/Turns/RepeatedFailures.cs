using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// What a turn does about a tool that keeps failing: the second failure of a tool carries a note beside the tool's own
/// error, and a call identical to one that failed, made after the tool has failed twice, is not run.
/// </summary>
/// <remarks>
/// A small model that is told to fix a call and call again often reports the change made without ever getting it to
/// succeed. The note tells it at the second failure that nothing was made and what to do about it; the refusal of a
/// third identical call spares it the same failure a third time and sends it to the person with what failed. A refusal is
/// a failure, so a reply that claims the change afterwards is held to it. A call the person said no to is their answer and
/// no failure of the tool. One instance serves one turn.
/// </remarks>
internal sealed class RepeatedFailures
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs <paramref name="run"/> for <paramref name="call"/> unless the call repeats one that failed after its tool failed
    /// twice, and returns its output, with the second-failure note below the tool's own error when this is the tool's second.
    /// A failure <paramref name="uncounted"/> reports is none of the tool's: a refusal that names the step to take first.
    /// </summary>
    public async Task<ToolOutput> RunAsync(LlmToolCall call, Func<Task<ToolOutput>> run, Func<bool>? uncounted = null)
    {
        var tool = call.Name.Name;
        var key = tool + "\n" + call.Arguments.GetRawText();
        lock (_gate)
        {
            if (_failures.GetValueOrDefault(tool) >= 2 && _failed.Contains(key))
            {
                _failures[tool]++;
                return new ToolOutput(
                    ToolHeadline.Lead(NotRun(tool), isError: true, pending: null), IsError: true);
            }
        }

        var output = await run();
        if (!output.IsError || output.Closes || output.Interrupts || output.Permission?.Reply == ToolPermission.Rejected
            || uncounted?.Invoke() == true)
            return output;

        int failures;
        lock (_gate)
        {
            failures = _failures[tool] = _failures.GetValueOrDefault(tool) + 1;
            _failed.Add(key);
        }

        return failures == 2 ? output with { Summary = output.Summary.TrimEnd('\n') + "\n\n" + SecondFailure(tool) } : output;
    }

    internal static string SecondFailure(string tool) =>
        $"This is the second failure of {tool} in this turn, and nothing has been made. Fix the cause and call it once "
        + "more, or tell the person it failed and why. Do not say it was made.";

    internal static string NotRun(string tool) =>
        $"Not run again: this exact {tool} call already failed in this turn, and running it again will not change the "
        + "outcome. Tell the person what failed and why, or change the call.";
}
