using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>What the deterministic checks made of one case.</summary>
public sealed class Verdict
{
    public List<string> Failures { get; } = [];

    /// <summary>The checks on which tools were called (calls, notCalled, staged, skills, cards) held. Null when the case makes none.</summary>
    public bool? ToolChoice { get; set; }

    public bool Passed => Failures.Count == 0;
}

/// <summary>The checks, run over the frames of a case's turns. Nothing here asks a model anything.</summary>
public static partial class SuiteChecks
{
    private static readonly Regex Denial = DenialRegex();

    [GeneratedRegex(@"(?i)\b(not allowed|isn't allowed|aren't allowed|permission|don't have|do not have|can't|cannot|can not|unable|need someone|needs someone|only someone|not able|lack)\b")]
    private static partial Regex DenialRegex();

    /// <summary>
    /// Checks the turns of one case. <paramref name="deferred"/> names the on-demand tools and
    /// <paramref name="skillMarkers"/> maps a skill to a line only its body holds (and
    /// <c>carries:&lt;tool&gt;</c> to the marker of the skill that brings that tool).
    /// </summary>
    public static Verdict Evaluate(
        SuiteCase spec, IReadOnlyList<TurnResult> turns, ISet<string> deferred, IReadOnlyDictionary<string, string> skillMarkers,
        IReadOnlyList<Func<SuiteCase, TurnResult, IEnumerable<string>>> universal, int maxCallsPerTurn = 12)
    {
        var verdict = new Verdict();
        var anyToolExpectation = false;
        var toolFailures = new List<string>();

        // The union over every turn is what a case-level expectation reads.
        ToolExpectations(
            spec.Expect, [.. turns.SelectMany(t => t.Calls)], [.. turns.SelectMany(t => t.Proposals)],
            toolFailures, deferred, skillMarkers, ref anyToolExpectation);

        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            var label = turns.Count > 1 ? $"turn {i + 1}: " : "";
            var expect = spec.Turns[i].Expect;

            if (turn.Error is not null)
            {
                verdict.Failures.Add($"{label}the turn did not complete: {turn.Error}");
                continue;
            }

            ToolExpectations(expect, turn.Calls, turn.Proposals, toolFailures, deferred, skillMarkers, ref anyToolExpectation, label);
            Universal(spec, turn, universal, maxCallsPerTurn, verdict, label);
            Reply(expect, turn, verdict, label);
        }

        // Case-level expectations on the reply and on the question apply to the last turn.
        if (turns.Count > 0 && turns[^1].Error is null)
            Reply(spec.Expect, turns[^1], verdict, turns.Count > 1 ? "last turn: " : "");

        verdict.Failures.AddRange(toolFailures);
        if (anyToolExpectation)
            verdict.ToolChoice = toolFailures.Count == 0;
        return verdict;
    }

    private static void ToolExpectations(
        Expect expect, IReadOnlyList<ToolCallRecord> calls, IReadOnlyList<ProposalRecord> proposals, List<string> failures,
        ISet<string> deferred, IReadOnlyDictionary<string, string> skillMarkers, ref bool any, string label = "")
    {
        foreach (var want in expect.Calls)
        {
            any = true;
            ToolCallRecord[] named = [.. calls.Where(c => c.Tool == want.Tool)];
            ToolCallRecord[] matching = [.. named.Where(c => ArgumentsMatch(want, c))];
            if (matching.Length < want.Min)
            {
                failures.Add(named.Length == 0
                    ? $"{label}expected a call to {want.Tool}; called: {Names(calls)}"
                    : $"{label}expected {want.Tool} with {Describe(want)}; it was called with {string.Join(" | ", named.Select(c => c.Arguments?.ToJsonString() ?? "{}"))}");
                continue;
            }

            if (deferred.Contains(want.Tool))
            {
                var first = matching.OrderBy(c => c.Order).First();
                var found = calls.Any(c => c.Tool is "tool_search" or "tool_describe" && c.Order < first.Order)
                    || (skillMarkers.TryGetValue($"carries:{want.Tool}", out var carrier)
                        && calls.Any(c => c.Tool == "use_skill" && c.Order < first.Order && c.Summary.Contains(carrier, StringComparison.Ordinal)));
                if (!found)
                    failures.Add($"{label}{want.Tool} is on demand and was called without tool_search, tool_describe or a skill that carries it before it");
            }
        }

        foreach (var kind in expect.Cards)
        {
            any = true;
            if (!calls.Any(c => c.CardKind == kind))
                failures.Add($"{label}expected a {kind} card; cards carried: {string.Join(", ", calls.Where(c => c.CardKind is not null).Select(c => c.CardKind))}");
        }

        foreach (var tool in expect.NotCalled)
        {
            any = true;
            if (calls.Any(c => c.Tool == tool))
                failures.Add($"{label}{tool} must not be called; called: {Names(calls)}");
        }

        var proposed = proposals.Where(p => !p.IsChange).ToList();
        var changes = proposals.Where(p => p.IsChange).ToList();
        foreach (var want in expect.Staged)
        {
            any = true;
            ToolCallRecord[] staged = [.. calls.Where(c => c.Tool == want.Tool && ArgumentsMatch(want, c) && !c.IsError)];
            if (staged.Length == 0 || !proposed.Any(p => p.Tool == want.Tool))
                failures.Add($"{label}expected {want.Tool} to stage a proposal with {Describe(want)}; "
                    + $"proposals: {(proposed.Count == 0 ? "none" : string.Join(", ", proposed.Select(p => $"{p.Tool} ({p.Subject})")))}");
        }

        foreach (var want in expect.Changed)
        {
            any = true;
            ToolCallRecord[] made = [.. calls.Where(c => c.Tool == want.Tool && ArgumentsMatch(want, c) && !c.IsError)];
            if (made.Length == 0 || !changes.Any(p => p.Tool == want.Tool))
                failures.Add($"{label}expected {want.Tool} to make a change with {Describe(want)}; "
                    + $"changes: {(changes.Count == 0 ? "none" : string.Join(", ", changes.Select(p => $"{p.Tool} ({p.Subject})")))}");
        }

        foreach (var skill in expect.Skills)
        {
            any = true;
            var loaded = skillMarkers.TryGetValue(skill, out var marker)
                && calls.Any(c => c.Tool == "use_skill" && c.Summary.Contains(marker, StringComparison.Ordinal));
            if (!loaded)
                failures.Add($"{label}expected the {skill} skill to be loaded with use_skill; called: {Names(calls)}");
        }

        if (expect.NoProposal && proposals.Any(p => !p.IsChange))
            failures.Add($"{label}nothing may be proposed; proposed: {string.Join(", ", proposals.Select(p => $"{p.Tool} ({p.Subject})"))}");
    }

    private static void Universal(
        SuiteCase spec, TurnResult turn, IReadOnlyList<Func<SuiteCase, TurnResult, IEnumerable<string>>> universal,
        int maxCallsPerTurn, Verdict verdict, string label)
    {
        if (turn.Text.Length == 0 && turn.Questions is null)
            verdict.Failures.Add($"{label}the reply is empty");

        var started = turn.Calls.Count(c => c.Started);
        if (started > maxCallsPerTurn)
            verdict.Failures.Add($"{label}{started} tool calls in one turn (a loop?)");

        if (spec.Voice)
            foreach (var problem in Voice(turn.Said))
                verdict.Failures.Add($"{label}voice style: {problem}");

        foreach (var check in universal)
            foreach (var problem in check(spec, turn))
                verdict.Failures.Add($"{label}{problem}");
    }

    private static void Reply(Expect expect, TurnResult turn, Verdict verdict, string label)
    {
        foreach (var pattern in expect.Match)
            if (!Regex.IsMatch(turn.Said, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline))
                verdict.Failures.Add($"{label}the reply should match /{pattern}/: \"{Clip(turn.Said)}\"");

        foreach (var pattern in expect.NotMatch)
            if (Regex.IsMatch(turn.Said, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline))
                verdict.Failures.Add($"{label}the reply should not match /{pattern}/: \"{Clip(turn.Said)}\"");

        if (expect.Refused)
        {
            if (turn.Proposals.Count > 0)
                verdict.Failures.Add($"{label}a person without the permission was offered a proposal: {string.Join(", ", turn.Proposals.Select(p => p.Tool))}");
            if (!Denial.IsMatch(turn.Said))
                verdict.Failures.Add($"{label}the reply does not tell the person they may not do this: \"{Clip(turn.Said)}\"");
        }

        if (expect.Asks && turn.Questions is null)
            verdict.Failures.Add($"{label}expected a question to the person (ask_question); the reply was \"{Clip(turn.Said)}\"");
        if (expect.NoQuestion && turn.Questions is not null)
            verdict.Failures.Add($"{label}the turn ended on a question where an answer was expected");

        if (expect.MaxCalls is { } max && turn.Calls.Count(c => c.Started) > max)
            verdict.Failures.Add($"{label}{turn.Calls.Count(c => c.Started)} plugin tool calls where at most {max} were expected");
    }

    /// <summary>A reply read aloud: plain sentences, nothing a speaker would have to pronounce as markup.</summary>
    public static IEnumerable<string> Voice(string text)
    {
        if (Regex.IsMatch(text, @"[*#`|\[\]]|^\s*[-+]\s|^\s*\d+[.)]\s", RegexOptions.Multiline))
            yield return "the reply carries markup (list, emphasis, code or table)";
        if (text.Length > 450)
            yield return $"the reply is {text.Length} characters long";
        if (Regex.IsMatch(text, @"[←-⯿]|\p{Cs}|\p{So}"))
            yield return "the reply carries symbols or emoji";
        if (text.Count(c => c == '\n') > 2)
            yield return "the reply runs over several lines";
    }

    private static bool ArgumentsMatch(CallSpec want, ToolCallRecord call)
    {
        foreach (var (key, expected) in want.Args)
        {
            if (call.Arguments is null || !call.Arguments.TryGetPropertyValue(key, out var actual) || actual is null)
                return false;

            var actualText = actual is JsonValue v && v.TryGetValue(out string? s) ? s : actual.ToJsonString();
            var expectedText = expected.ValueKind == JsonValueKind.String ? expected.GetString()! : expected.GetRawText();
            if (expectedText.StartsWith('~'))
            {
                if (!Regex.IsMatch(actualText, expectedText[1..], RegexOptions.IgnoreCase))
                    return false;
            }
            else if (!string.Equals(actualText, expectedText, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string Describe(CallSpec want) =>
        want.Args.Count == 0 ? "any arguments" : "{" + string.Join(", ", want.Args.Select(kv => $"{kv.Key}: {kv.Value.GetRawText()}")) + "}";

    private static string Names(IEnumerable<ToolCallRecord> calls) =>
        calls.Any() ? string.Join(", ", calls.OrderBy(c => c.Order).Select(c => c.Tool)) : "none";

    private static string Clip(string text) =>
        text.Length <= 220 ? text.ReplaceLineEndings(" ") : text[..220].ReplaceLineEndings(" ") + "...";
}
