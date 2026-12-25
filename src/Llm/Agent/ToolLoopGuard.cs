using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>What the guard does about one call.</summary>
internal enum LoopAction
{
    /// <summary>The call runs and its result is read as it is.</summary>
    Allow,

    /// <summary>The call ran; its result carries guidance.</summary>
    Warn,

    /// <summary>The call is not run, and the turn ends after its round.</summary>
    Block,

    /// <summary>The call ran, and the turn ends after its round.</summary>
    Halt,

    /// <summary>The call is not run, and the model is asked once more with its tools disabled, so the turn ends on its answer.</summary>
    Close,
}

/// <summary>One verdict of the guard: what to do, why, and the words the model or the person reads.</summary>
internal sealed record LoopDecision(LoopAction Action, string Code, string Message, string Tool, int Count)
{
    public static LoopDecision Allow(string tool, int count = 0) => new(LoopAction.Allow, "allow", "", tool, count);

    public bool Stops => Action is LoopAction.Block or LoopAction.Halt;

    /// <summary>Whether the call is refused: it does not run, whether the turn then ends or the model answers.</summary>
    public bool Refuses => Action is LoopAction.Block or LoopAction.Halt or LoopAction.Close;
}

/// <summary>What the model reads instead of, or after, a result: a reference for a repeat and a note on a loop.</summary>
internal sealed record LoopObservation(string? Notice, string? Stub);

/// <summary>How the loop guard classifies a tool.</summary>
internal sealed record ToolTraits(bool Idempotent, bool Mutating, bool Repeatable, bool FailureTolerant, bool General = false)
{
    public static ToolTraits Of(LlmToolDefinition? tool) => tool is null
        ? new ToolTraits(false, false, false, false)
        : new ToolTraits(
            tool.Kind is ToolKinds.Read or ToolKinds.Search or ToolKinds.Fetch,
            tool.Kind is ToolKinds.Write or ToolKinds.Reversible,
            tool.Repeatable,
            tool.FailureTolerant,
            tool.General);
}

/// <summary>The tool classes the guard reads off <see cref="LlmToolDefinition.Kind"/>.</summary>
internal static class ToolKinds
{
    public const string Read = "read";
    public const string Search = "search";
    public const string Fetch = "fetch";
    public const string Write = "write";
    public const string Reversible = "reversible";
}

/// <summary>
/// The tool-call loop guard of one turn, ported from Hermes Agent's <c>ToolCallGuardrailController</c>: its
/// detectors, thresholds, decision codes and wording. It decides and records; the agent loop turns a decision
/// into guidance appended to a result, a refused call, or an ended turn.
/// </summary>
/// <remarks>
/// <para>
/// Three counts run per turn. A call failing again with the same arguments (exact failure), one tool failing
/// whatever it is asked (same-tool failure), and an idempotent call answering the same thing again (no
/// progress). Each warns from one threshold and, with hard stops on, blocks or halts from a higher one. A
/// failure-tolerant tool is never halted for failing with different arguments. A mutating call that succeeds
/// is progress: the next retry of a failed call is a new experiment, and the same-tool counts start over.
/// </para>
/// <para>
/// Beside the counts, a streak of identical calls with identical results draws a note from the third on, and a
/// repeating cycle of two to four such calls does the same; a poller is exempt from both, and a cycle made only
/// of pollers is too. From the second identical result on, a result of 512 characters or more is replaced by a
/// reference to the first. With hard stops on, a streak or a cycle reaching the no-progress block threshold halts
/// the turn.
/// </para>
/// <para>
/// A tool that stands for every action, a shell, is mutating whatever it runs, so none of the counts above sees it going round
/// in circles. Its calls are held to one of their own: how many in a row brought nothing new, each answering what the turn had seen
/// before, times printed in it aside. A short answer, which a change gives as often as a look, is nothing new only for a call
/// made before. A new answer, and a change by another tool, start it over.
/// </para>
/// <para>
/// Hard stops are off for a turn a person follows, as for one a person attends in Hermes; warnings never stop a call.
/// Without them the two repeats that can only come out the same (an identical call failing again, an identical read
/// answering the same again) still close at the block thresholds: the call is not run and the model answers next.
/// </para>
/// </remarks>
internal sealed partial class ToolLoopGuard
{
    internal const int IdenticalCallThreshold = 3;
    private const int MaxCyclePeriod = 4;
    private const int CycleHistory = 64;
    internal const int StubMinChars = 512;
    private const int NewsMinChars = 80;
    private const int ArgsPreviewChars = 120;

    private readonly ToolLoopOptions _options;
    private readonly Func<string, ToolTraits> _traits;
    private readonly Func<bool>? _hardStopWhen;

    private readonly Dictionary<string, int> _exactFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sameToolFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _progressSinceFailure = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Hash, int Count)> _noProgress = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gaveWay = new(StringComparer.Ordinal);

    private readonly Dictionary<string, HashSet<string>> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _answers = new(StringComparer.Ordinal);
    private int _nothingNew;

    private string? _streakSignature;
    private string _streakHash = "";
    private int _streakCount;
    private string _streakFirstCallId = "";
    private readonly LinkedList<(string Signature, string Hash, bool Repeatable)> _history = new();

    /// <param name="options">The thresholds, and whether hard stops are on throughout.</param>
    /// <param name="traits">What each tool is: its class, and whether it repeats or tolerates failure.</param>
    /// <param name="hardStopWhen">Asked at each decision whether hard stops apply now, beside the options' own switch.</param>
    public ToolLoopGuard(ToolLoopOptions options, Func<string, ToolTraits> traits, Func<bool>? hardStopWhen = null)
    {
        _options = options;
        _traits = traits;
        _hardStopWhen = hardStopWhen;
    }

    private bool HardStop => _options.HardStop || _hardStopWhen?.Invoke() == true;

    /// <summary>The decision that ends the turn, once one was made.</summary>
    public LoopDecision? Halt { get; private set; }

    /// <summary>Whether <paramref name="call"/> may run. A refusal ends the turn after its round.</summary>
    public LoopDecision BeforeCall(LlmToolCall call)
    {
        var tool = call.Name.Name;
        var signature = Signature(call);
        var exact = _progressSinceFailure.GetValueOrDefault(signature) ? 0 : _exactFailures.GetValueOrDefault(signature);

        if ((_nothingNew >= _options.NothingNewBlockAfter && _seen.ContainsKey(signature))
            || (_nothingNew >= _options.NothingNewEndAfter && _traits(tool).General))
            return Decide(HardStop ? LoopAction.Block : LoopAction.Close, "nothing_new_close", tool, _nothingNew,
                $"{tool} was not run: the last {_nothingNew} calls brought nothing new. "
                + "Answer the person now: what you found, what you tried, and what is still not done.");

        // Without hard stops a repeat that can only come out the same is still not run: the model answers instead.
        // A small model reads past the warnings and makes the same call until something stops it.
        if (!HardStop)
        {
            if (exact >= _options.ExactFailureBlockAfter)
                return Decide(LoopAction.Close, "repeated_exact_failure_close", tool, exact,
                    $"{tool} was not run again: it failed {exact} times with these same arguments. "
                    + "Answer the person now: say what failed and why, from the results.");

            if (IsIdempotent(tool) && _noProgress.TryGetValue(signature, out var unchanged)
                && unchanged.Count >= _options.NoProgressBlockAfter)
                return Decide(LoopAction.Close, "idempotent_no_progress_close", tool, unchanged.Count,
                    $"{tool} was not run again: it returned the same result {unchanged.Count} times. "
                    + "Answer the person now from the results you have.");

            return LoopDecision.Allow(tool);
        }

        if (exact >= _options.ExactFailureBlockAfter)
            return Decide(LoopAction.Block, "repeated_exact_failure_block", tool, exact,
                $"Blocked {tool}: the same tool call failed {exact} times with identical arguments. "
                + "Stop retrying it unchanged; change strategy or explain the blocker.");

        if (IsIdempotent(tool) && _noProgress.TryGetValue(signature, out var record)
            && record.Count >= _options.NoProgressBlockAfter)
            return Decide(LoopAction.Block, "idempotent_no_progress_block", tool, record.Count,
                $"Blocked {tool}: this read-only call returned the same result {record.Count} times. "
                + "Stop repeating it unchanged; use the result already provided or try a different query.");

        return LoopDecision.Allow(tool);
    }

    // What a failing tool has produced: a tool that makes changes has made nothing, and a reply must not say it did.
    private static string Outcome(ToolTraits traits) => traits.Mutating ? ", and nothing has been made" : "";

    private static string Unsaid(ToolTraits traits) => traits.Mutating ? "Do not say it was made." : "Do not report a result it did not give.";

    /// <summary>Records how <paramref name="call"/> ended and returns the guidance its result carries, if any.</summary>
    public LoopDecision AfterCall(LlmToolCall call, string result, bool failed)
    {
        var tool = call.Name.Name;
        var signature = Signature(call);
        var traits = _traits(tool);

        if (failed)
        {
            // A failing call is a replay only if nothing landed in between.
            if (_progressSinceFailure.Remove(signature, out var progressed) && progressed)
                _exactFailures.Remove(signature);

            var exact = _exactFailures[signature] = _exactFailures.GetValueOrDefault(signature) + 1;
            var same = _sameToolFailures[tool] = _sameToolFailures.GetValueOrDefault(tool) + 1;
            _noProgress.Remove(signature);

            if (HardStop && !traits.FailureTolerant && same >= _options.SameToolFailureHaltAfter)
                return Decide(LoopAction.Halt, "same_tool_failure_halt", tool, same,
                    $"Stopped {tool}: it failed {same} times this turn. "
                    + "Stop retrying the same failing tool path and choose a different approach.");

            if (_options.WarningsEnabled && exact >= _options.ExactFailureWarnAfter)
                return Decide(LoopAction.Warn, "repeated_exact_failure_warning", tool, exact,
                    $"{tool} has failed {exact} times with identical arguments{Outcome(traits)}. Running it again will not change the "
                    + "outcome: change the call, or tell the person what failed and why. " + Unsaid(traits));

            if (_options.WarningsEnabled && same >= _options.SameToolFailureWarnAfter)
                return Decide(LoopAction.Warn, "same_tool_failure_warning", tool, same,
                    $"{tool} has failed {same} times this turn{Outcome(traits)}. Read the last error: fix the cause and call it "
                    + "once more, change approach, or answer the person with what you already have and say it failed. " + Unsaid(traits));

            return LoopDecision.Allow(tool, exact);
        }

        _exactFailures.Remove(signature);
        _sameToolFailures.Remove(tool);

        // A mutation that landed is progress for every failing call still counted this turn.
        if (traits.Mutating)
        {
            foreach (var failing in _exactFailures.Keys)
                _progressSinceFailure[failing] = true;
            _sameToolFailures.Clear();
        }

        if (traits.General)
        {
            if (!_seen.TryGetValue(signature, out var results))
                _seen[signature] = results = new HashSet<string>(StringComparer.Ordinal);
            var told = Duration().Replace(result, "");
            var hashed = Hash(told);
            var known = !results.Add(hashed);
            known |= !_answers.Add(hashed) && told.Length >= NewsMinChars;
            _nothingNew = known ? _nothingNew + 1 : 0;
            if (_options.WarningsEnabled && _nothingNew >= _options.NothingNewWarnAfter)
                return Decide(LoopAction.Warn, "nothing_new_warning", tool, _nothingNew,
                    $"The last {_nothingNew} calls of {tool} brought nothing new: each returned what you had already seen. More variations will not help. "
                    + "Read those results again. If you know what to change, change it now; otherwise use a different program or approach, "
                    + "or tell the person where you are stuck.");
        }
        else if (traits.Mutating)
        {
            _nothingNew = 0;
        }

        if (!IsIdempotent(tool))
        {
            _noProgress.Remove(signature);
            return LoopDecision.Allow(tool);
        }

        var hash = Hash(result);
        var repeat = _noProgress.TryGetValue(signature, out var previous) && previous.Hash == hash ? previous.Count + 1 : 1;
        _noProgress[signature] = (hash, repeat);
        if (_options.WarningsEnabled && repeat >= _options.NoProgressWarnAfter && !traits.Repeatable)
            return Decide(LoopAction.Warn, "idempotent_no_progress_warning", tool, repeat,
                $"{tool} returned the same result {repeat} times. Use the result already provided "
                + "or change the query instead of repeating it unchanged.");

        return LoopDecision.Allow(tool, repeat);
    }

    /// <summary>
    /// Records that the answer of <paramref name="call"/> left the conversation to make room: the same call brings it back and
    /// is then no repeat. Once for a call, so two that push each other out are held to the counts like any other loop.
    /// </summary>
    public void GaveWay(LlmToolCall call)
    {
        var signature = Signature(call);
        if (!_gaveWay.Add(signature))
            return;
        _noProgress.Remove(signature);
        if (_streakSignature == signature)
            _streakSignature = null;
    }

    /// <summary>
    /// Records that a rule refused <paramref name="call"/>. A refusal is no failure of the tool, so it draws no warning and
    /// other calls of the tool are not held to it; the same call made again can only be refused again, so it counts
    /// toward the bound past which it is not run.
    /// </summary>
    public LoopDecision AfterRefusal(LlmToolCall call)
    {
        var signature = Signature(call);
        if (_progressSinceFailure.Remove(signature, out var progressed) && progressed)
            _exactFailures.Remove(signature);
        return LoopDecision.Allow(call.Name.Name, _exactFailures[signature] = _exactFailures.GetValueOrDefault(signature) + 1);
    }

    /// <summary>
    /// Tracks identical calls with identical results: a note from the third in a row or the third lap of a
    /// cycle, and a reference in place of a repeated result long enough to be worth replacing.
    /// </summary>
    public LoopObservation ObserveCall(LlmToolCall call, string result, bool failed)
    {
        var tool = call.Name.Name;
        var signature = Signature(call);
        var hash = Hash(result);
        var repeatable = _traits(tool).Repeatable;

        if (signature == _streakSignature && hash == _streakHash)
        {
            _streakCount++;
        }
        else
        {
            _streakSignature = signature;
            _streakHash = hash;
            _streakCount = 1;
            _streakFirstCallId = call.Id ?? "";
        }

        string? notice = null;
        if (!repeatable && _streakCount >= IdenticalCallThreshold)
        {
            notice = $"[note: this is the {Ordinal(_streakCount)} consecutive identical call to {tool} with identical "
                     + "arguments returning the same result. Do not repeat it — change arguments, use a different "
                     + "tool, or proceed with what you have.]";
            if (HardStop && _streakCount >= _options.NoProgressBlockAfter && Halt is null)
                Decide(LoopAction.Halt, "identical_call_streak_halt", tool, _streakCount,
                    $"Stopped {tool}: the same call with identical arguments returned the same result "
                    + $"{_streakCount} times in a row. Stop repeating it unchanged; use the result already provided "
                    + "or change strategy.");
        }

        _history.AddLast((signature, hash, repeatable));
        if (_history.Count > CycleHistory)
            _history.RemoveFirst();

        if (notice is null && DetectCycle() is { } cycle)
        {
            notice = $"[note: the last {cycle.Laps} rounds repeated the same cycle of {cycle.Period} tool calls "
                     + $"(ending with {tool}) with identical arguments and identical results. Do not repeat the batch — "
                     + "change arguments, use a different tool, or proceed with what you have.]";
            if (HardStop && cycle.Laps >= _options.NoProgressBlockAfter && Halt is null)
                Decide(LoopAction.Halt, "identical_cycle_halt", tool, cycle.Laps,
                    $"Stopped {tool}: the same repeating cycle of tool calls (period {cycle.Period}) with identical "
                    + $"arguments and identical results has run {cycle.Laps} times. Repeating the batch unchanged is "
                    + "not progress; use the results already provided or change strategy.");
        }

        string? stub = null;
        if (_streakCount >= 2 && !failed && result.Length >= StubMinChars)
        {
            var preview = Canonical(call.Arguments);
            if (preview.Length > ArgsPreviewChars)
                preview = preview[..ArgsPreviewChars] + "…";
            var reference = _streakFirstCallId.Length > 0 ? $" (call_id {_streakFirstCallId})" : "";
            stub = $"[note: this result is byte-identical to the {tool} result earlier this turn{reference}. "
                   + $"Refer to that result; it has not changed. Args: {preview}]";
        }

        return new LoopObservation(notice, stub);
    }

    /// <summary>
    /// The guidance a decision appends to the result the model reads: its message as a note, in the form of the guard's
    /// other notes. The decision's code and count are for the log; in the model's text they are words it has no use for.
    /// </summary>
    public static string Guidance(LoopDecision decision) =>
        decision.Action is LoopAction.Warn or LoopAction.Halt && decision.Message.Length > 0
            ? $"\n\n[note: {decision.Message}]"
            : "";

    /// <summary>The reply a person reads when the guard ends the turn.</summary>
    public static string HaltReply(LoopDecision decision) =>
        $"I stopped retrying because I kept running {decision.Tool} {decision.Count} times without making progress. "
        + "The last result above shows what blocked it. Tell me how you'd like to proceed, or send `continue` and "
        + "I'll try a different approach.";

    private bool IsIdempotent(string tool)
    {
        var traits = _traits(tool);
        return traits.Idempotent && !traits.Mutating;
    }

    private LoopDecision Decide(LoopAction action, string code, string tool, int count, string message)
    {
        var decision = new LoopDecision(action, code, message, tool, count);
        if (decision.Stops)
            Halt = decision;
        return decision;
    }

    /// <summary>
    /// The smallest period from 2 to 4 whose trailing laps, identical call and result at every position, number
    /// at least the identical-call threshold, with how many laps; null when there is none. A cycle made only of
    /// pollers is not one.
    /// </summary>
    private (int Period, int Laps)? DetectCycle()
    {
        var history = _history.ToArray();
        for (var period = 2; period <= MaxCyclePeriod; period++)
        {
            if (history.Length < period * IdenticalCallThreshold)
                continue;

            var laps = 1;
            while (true)
            {
                var start = history.Length - period * (laps + 1);
                if (start < 0)
                    break;

                var equal = true;
                for (var i = 0; i < period && equal; i++)
                {
                    var earlier = history[start + i];
                    var latest = history[history.Length - period + i];
                    equal = earlier.Signature == latest.Signature && earlier.Hash == latest.Hash;
                }

                if (!equal)
                    break;
                laps++;
            }

            if (laps < IdenticalCallThreshold)
                continue;

            var allPollers = true;
            for (var i = history.Length - period; i < history.Length; i++)
                allPollers &= history[i].Repeatable;
            if (allPollers)
                continue;

            return (period, laps);
        }

        return null;
    }

    // How long a run took differs each time and says nothing new.
    [GeneratedRegex(@"\d+(?:\.\d+)?\s?(?:ms|s|sec|seconds)\b")]
    private static partial Regex Duration();

    private static string Signature(LlmToolCall call) => $"{call.Name.Name}\n{Canonical(call.Arguments)}";

    /// <summary>
    /// What the guard compares of a result: its text and, when it shows pictures, what they are, so the same words over
    /// another picture (a screen that moved on) are another result.
    /// </summary>
    public static string Compared(string output, IReadOnlyList<LlmImage>? images) =>
        images is not { Count: > 0 }
            ? output
            : output + string.Concat(images.Select(i => "\n" + Convert.ToHexString(TheKrystalShip.Hashing.Sha256.HashData(i.Bytes))));

    private static string Hash(string result) => Convert.ToHexString(TheKrystalShip.Hashing.Sha256.HashData(Encoding.UTF8.GetBytes(result)));

    private static string Ordinal(int count) =>
        count + (count % 100 is >= 11 and <= 13 ? "th" : (count % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    /// <summary>The JSON text of <paramref name="value"/> with object properties in a fixed order.</summary>
    internal static string Canonical(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, value);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray())
                    Write(writer, element);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
