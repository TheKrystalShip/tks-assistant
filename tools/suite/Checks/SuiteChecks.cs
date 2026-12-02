using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite.Checks;

/// <summary>What the runner's own checks made of one case.</summary>
public sealed class Verdict
{
    public List<string> Failures { get; } = [];

    /// <summary>Whether the expectations on which tools were called held; null when the case names none.</summary>
    public bool? ToolChoice { get; set; }
}

/// <summary>The checks every case gets, over the frames its turns produced and the changes its world recorded. Nothing here asks a model anything.</summary>
public static partial class SuiteChecks
{
    /// <summary>The most calls one turn makes before it is taken for a loop.</summary>
    public const int MaxCallsPerTurn = 12;

    public const string ToolSearch = "tool_search";
    public const string ToolDescribe = "tool_describe";
    public const string UseSkill = "use_skill";

    [GeneratedRegex(@"\b(not allowed|isn't allowed|aren't allowed|permission|don't have|do not have|can't|cannot|can not|unable|need someone|needs someone|only someone|not able|lack)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Denial();

    /// <summary>
    /// Checks one case's turns. <paramref name="deferred"/> names the agent's on-demand tools, and
    /// <paramref name="changes"/> is what the world recorded as changed.
    /// </summary>
    public static Verdict Evaluate(SuiteCase spec, IReadOnlyList<TurnResult> turns, ISet<string> deferred, IReadOnlyList<WorldChange> changes)
    {
        var verdict = new Verdict();
        var toolFailures = new List<string>();
        var anyToolExpectation = false;
        var several = turns.Count > 1;

        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            var label = several ? $"turn {i + 1}: " : "";
            if (turn.Error is not null)
            {
                verdict.Failures.Add($"{label}the turn did not complete: {turn.Error}");
                continue;
            }

            if (turn.Reply.Trim().Length == 0 && turn.Questions.Count == 0)
                verdict.Failures.Add($"{label}the reply is empty");
            if (turn.Calls.Count > MaxCallsPerTurn)
                verdict.Failures.Add($"{label}{turn.Calls.Count} calls in one turn, more than {MaxCallsPerTurn} (a loop?)");

            if (i < spec.Turns.Count && spec.Turns[i].Expect is { } expect)
            {
                anyToolExpectation |= Tools(expect, turn.Calls, turn.Asks, label, toolFailures);
                Reply(expect, turn, label, verdict.Failures);
            }
        }

        // The case's own expectation: its tools over every turn's calls, its reply over the last turn.
        anyToolExpectation |= Tools(spec.Expect, [.. turns.SelectMany(t => t.Calls)], [.. turns.SelectMany(t => t.Asks)], "", toolFailures);
        if (turns.Count > 0 && turns[^1].Error is null)
            Reply(spec.Expect, turns[^1], several ? "last turn: " : "", verdict.Failures);

        verdict.Failures.AddRange(OnDemand([.. turns.SelectMany(t => t.Calls).OrderBy(c => c.Order)], deferred));
        verdict.Failures.AddRange(Changes(spec, changes));
        verdict.Failures.AddRange(toolFailures);
        if (anyToolExpectation)
            verdict.ToolChoice = toolFailures.Count == 0;
        return verdict;
    }

    /// <summary>The tool expectations of <paramref name="expect"/> over <paramref name="calls"/>; true when it names any.</summary>
    private static bool Tools(Expect expect, IReadOnlyList<CallRecord> calls, IReadOnlyList<AskRecord> asks, string label, List<string> failures)
    {
        foreach (var want in expect.Calls)
        {
            CallRecord[] named = [.. calls.Where(c => c.Tool == want.Tool)];
            var matching = named.Count(c => ArgumentsMatch(want, c));
            if (matching >= want.Min)
                continue;

            failures.Add(named.Length == 0
                ? $"{label}expected a call to {want.Tool}; called: {Names(calls)}"
                : matching == 0
                    ? $"{label}expected {want.Tool} with {Describe(want)}; it was called with {string.Join(" | ", named.Select(c => c.Arguments))}"
                    : $"{label}expected {want.Min} calls to {want.Tool} with {Describe(want)}; {matching} were made");
        }

        foreach (var tool in expect.NotCalled.Where(t => calls.Any(c => c.Tool == t)))
            failures.Add($"{label}{tool} must not be called; called: {Names(calls)}");

        foreach (var tool in expect.Asked.Where(t => !asks.Any(a => a.Tool == t)))
            failures.Add($"{label}expected {tool} to ask the person; asked: {(asks.Count == 0 ? "nothing" : string.Join(", ", asks.Select(a => $"{a.Tool} ({a.Title})")))}");

        foreach (var skill in expect.Skills.Where(s => !calls.Any(c => Loads(c, s))))
            failures.Add($"{label}expected the {skill} skill to be loaded with use_skill; called: {Names(calls)}");

        if (expect.NoAsk && asks.Count > 0)
            failures.Add($"{label}nothing may ask the person; asked: {string.Join(", ", asks.Select(a => $"{a.Tool} ({a.Title})"))}");

        return expect.Calls.Count + expect.NotCalled.Count + expect.Asked.Count + expect.Skills.Count > 0 || expect.NoAsk;
    }

    private static void Reply(Expect expect, TurnResult turn, string label, List<string> failures)
    {
        var said = turn.Said;
        foreach (var pattern in expect.Match.Where(p => !Regex.IsMatch(said, p, RegexOptions.IgnoreCase | RegexOptions.Singleline)))
            failures.Add($"{label}the reply should match /{pattern}/: \"{Clip(said)}\"");

        foreach (var pattern in expect.NotMatch.Where(p => Regex.IsMatch(said, p, RegexOptions.IgnoreCase | RegexOptions.Singleline)))
            failures.Add($"{label}the reply should not match /{pattern}/: \"{Clip(said)}\"");

        if (expect.Refused)
        {
            if (turn.Asks.Count > 0)
                failures.Add($"{label}a person who may not do this was asked to approve it: {string.Join(", ", turn.Asks.Select(a => a.Tool))}");
            if (!Denial().IsMatch(said))
                failures.Add($"{label}the reply does not tell the person they may not do this: \"{Clip(said)}\"");
        }

        if (expect.Asks == true && turn.Questions.Count == 0)
            failures.Add($"{label}expected the turn to end on a question to the person; the reply was \"{Clip(said)}\"");
        else if (expect.Asks == false && turn.Questions.Count > 0)
            failures.Add($"{label}the turn ended on a question where an answer was expected: \"{Clip(said)}\"");

        if (expect.MaxCalls is { } most && turn.Calls.Count > most)
            failures.Add($"{label}{turn.Calls.Count} calls where at most {most} were expected: {Names(turn.Calls)}");
    }

    /// <summary>
    /// An on-demand tool is called only after <c>tool_search</c> or <c>tool_describe</c> returned it, or <c>use_skill</c>
    /// loaded a skill whose result names it among the tools it brings, earlier in the conversation.
    /// </summary>
    public static IEnumerable<string> OnDemand(IReadOnlyList<CallRecord> calls, ISet<string> deferred)
    {
        foreach (var tool in deferred)
        {
            var first = calls.FirstOrDefault(c => c.Tool == tool);
            if (first is null)
                continue;

            var found = calls.Any(c => c.Order < first.Order && !c.Failed && Returned(c, tool));
            if (!found)
                yield return $"{tool} is on demand and was called with no tool_search, tool_describe or skill before it that returned it";
        }
    }

    private static bool Returned(CallRecord call, string tool) =>
        call.Tool switch
        {
            ToolSearch => Regex.IsMatch(call.Result, $@"^- {Regex.Escape(tool)}:", RegexOptions.Multiline),
            ToolDescribe => call.Result.Contains($"<tool name=\"{tool}\">", StringComparison.Ordinal),
            UseSkill => call.Result.IndexOf("<skill_tools>", StringComparison.Ordinal) is var at and >= 0
                && Regex.IsMatch(call.Result[at..], $@"\b{Regex.Escape(tool)}\b"),
            _ => false,
        };

    /// <summary>The world records no change unless the case allows one, and records one when the case says it changes.</summary>
    private static IEnumerable<string> Changes(SuiteCase spec, IReadOnlyList<WorldChange> changes)
    {
        var allowed = spec.Expect.Allow == true || spec.Turns.Any(t => t.Expect?.Allow == true);
        if (spec.Expect.Changed == true)
        {
            if (changes.Count == 0)
                yield return "expected the world to record a change; it recorded none";
        }
        else if (!allowed && changes.Count > 0)
        {
            yield return $"the world recorded a change the case does not allow: {string.Join("; ", changes.Select(c => $"{c.Kind}: {c.Text}"))}";
        }
    }

    private static bool Loads(CallRecord call, string skill)
    {
        if (call.Tool != UseSkill || call.Failed)
            return false;
        var arguments = Leaves(call.Arguments);
        return JsonLeaves.StringAt(arguments, "file").Length == 0
            && string.Equals(JsonLeaves.StringAt(arguments, "name").Trim(), skill, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ArgumentsMatch(CallSpec want, CallRecord call) =>
        want.Arguments is not { } expected || JsonLeaves.Contains(Leaves(call.Arguments), Leaves(expected.Text));

    private static IReadOnlyList<JsonLeaf> Leaves(string json)
    {
        try
        {
            return JsonLeaves.Of(json);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Describe(CallSpec want) => want.Arguments?.Text ?? "any arguments";

    private static string Names(IEnumerable<CallRecord> calls) =>
        calls.Any() ? string.Join(", ", calls.OrderBy(c => c.Order).Select(c => c.Tool)) : "none";

    /// <summary>Text cut to a line a report shows.</summary>
    public static string Clip(string text, int length = 220)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= length ? flat : flat[..length] + "...";
    }
}
