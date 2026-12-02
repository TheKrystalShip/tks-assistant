using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using TheKrystalShip.Assistant.Suite.Checks;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite.Report;

/// <summary>What came of one case.</summary>
public sealed class CaseOutcome
{
    public string Id { get; set; } = "";

    public string Group { get; set; } = "";

    public string Title { get; set; } = "";

    public bool Passed => Failures.Count == 0;

    public bool? ToolChoice { get; set; }

    public List<string> Failures { get; set; } = [];

    public List<TurnResult> Turns { get; set; } = [];

    public IReadOnlyList<WorldChange> Changes { get; set; } = [];

    public double Seconds => Turns.Sum(t => t.Seconds);

    /// <summary>The turns as the world server's checks read them.</summary>
    public Transcript Transcript() =>
        new([.. Turns.Select(t => new TranscriptTurn(
            t.Say, t.Reply,
            [.. t.Calls.Select(c => new TranscriptCall(c.Tool, c.Arguments, c.Result, c.Failed, c.Card))],
            [.. t.Asks.Select(a => a.Tool)],
            [.. t.Questions.Select(q => q.Question)]))]);
}

/// <summary>The numbers a run is judged by.</summary>
public sealed record SuiteSummary(int Cases, int Passed, int ToolChoiceCases, int ToolChoiceRight, int Turns, double? MedianSeconds, double? P90Seconds);

// The record of one case as its file holds it.

public sealed record FrameRecord(string Event, double At, RawJson Data);

public sealed record TurnRecord(
    string Say, string Reply, string? Error, double Seconds, int? PromptTokens, int? CachedTokens, int? ResponseTokens,
    IReadOnlyList<FrameRecord> Frames);

public sealed record CaseRecord(
    string Id, string Group, string Title, bool Passed, bool? ToolChoice, IReadOnlyList<string> Failures,
    IReadOnlyList<WorldChange> Changes, Transcript Transcript, IReadOnlyList<TurnRecord> Turns);

/// <summary>Writes a run: a file per case with its transcript and every frame, and the report a person reads.</summary>
public static class SuiteReport
{
    // A record is read by a person in an editor: quotes and non-ASCII letters stay as they are.
    private static readonly SuiteJsonContext Readable = new(new JsonSerializerOptions(SuiteJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static SuiteSummary Summarize(IReadOnlyList<CaseOutcome> outcomes)
    {
        var times = outcomes.SelectMany(o => o.Turns).Where(t => t.Error is null).Select(t => t.Seconds).Order().ToArray();
        var choosing = outcomes.Where(o => o.ToolChoice is not null).ToArray();
        return new SuiteSummary(
            outcomes.Count, outcomes.Count(o => o.Passed), choosing.Length, choosing.Count(o => o.ToolChoice == true),
            times.Length, times.Length > 0 ? Percentile(times, 0.5) : null, times.Length > 0 ? Percentile(times, 0.9) : null);
    }

    /// <summary>Writes <c>report.md</c> and a <c>&lt;case&gt;.json</c> per case into <paramref name="directory"/>; answers the report.</summary>
    /// <param name="profile">The model profile the harness ran, as the report names it.</param>
    public static string Write(string directory, string agent, string profile, IReadOnlyList<CaseOutcome> outcomes, DateTimeOffset started)
    {
        Directory.CreateDirectory(directory);
        foreach (var outcome in outcomes)
            File.WriteAllText(Path.Combine(directory, FileName(outcome.Id) + ".json"), JsonSerializer.Serialize(Record(outcome), Readable.CaseRecord));

        var markdown = Markdown(agent, profile, outcomes, started, Summarize(outcomes));
        File.WriteAllText(Path.Combine(directory, "report.md"), markdown);
        return markdown;
    }

    private static CaseRecord Record(CaseOutcome outcome) =>
        new(
            outcome.Id, outcome.Group, outcome.Title, outcome.Passed, outcome.ToolChoice, outcome.Failures, outcome.Changes,
            outcome.Transcript(),
            [.. outcome.Turns.Select(t => new TurnRecord(
                t.Say, t.Reply, t.Error, t.Seconds, t.PromptTokens, t.CachedTokens, t.ResponseTokens,
                [.. t.Frames.Select(f => new FrameRecord(f.Event, f.At, f.Data))]))]);

    private static string Markdown(string agent, string profile, IReadOnlyList<CaseOutcome> outcomes, DateTimeOffset started, SuiteSummary summary)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"# Suite run: {agent}").AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Started {started:yyyy-MM-dd HH:mm} UTC, model profile {profile}.").AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"- Pass rate: {summary.Passed}/{summary.Cases}{Share(summary.Passed, summary.Cases)}");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"- Tool-choice accuracy: {summary.ToolChoiceRight}/{summary.ToolChoiceCases}{Share(summary.ToolChoiceRight, summary.ToolChoiceCases)} (the cases that name tools to call or avoid, asks or skills)");
        if (summary.MedianSeconds is { } median)
            text.AppendLine(CultureInfo.InvariantCulture, $"- Turn time: median {median:0.0} s, p90 {summary.P90Seconds:0.0} s, over {summary.Turns} turns");
        text.AppendLine();

        text.AppendLine("| Case | Group | Result | Tool choice | Turns | Seconds | Prompt tokens | Calls |");
        text.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var o in outcomes)
        {
            var choice = o.ToolChoice is null ? "-" : o.ToolChoice == true ? "right" : "wrong";
            var prompt = string.Join("/", o.Turns.Select(t => t.PromptTokens?.ToString(CultureInfo.InvariantCulture) ?? "-"));
            var calls = string.Join(", ", o.Turns.SelectMany(t => t.Calls).OrderBy(c => c.Order).Select(c => c.Tool));
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {o.Id} | {o.Group} | {(o.Passed ? "pass" : "FAIL")} | {choice} | {o.Turns.Count} | {o.Seconds:0.0} | {prompt} | {calls} |");
        }

        var failed = outcomes.Where(o => !o.Passed).ToArray();
        if (failed.Length > 0)
        {
            text.AppendLine().AppendLine("## Failures").AppendLine();
            foreach (var o in failed)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"### {o.Id} ({o.Group}): {o.Title}").AppendLine();
                foreach (var failure in o.Failures)
                    text.AppendLine(CultureInfo.InvariantCulture, $"- {failure}");
                text.AppendLine().AppendLine("```").Append(Excerpt(o)).AppendLine("```").AppendLine();
            }
        }

        return text.ToString();
    }

    /// <summary>The turns of a case as a reader follows them.</summary>
    public static string Excerpt(CaseOutcome outcome)
    {
        var text = new StringBuilder();
        foreach (var turn in outcome.Turns)
        {
            text.Append("person: ").AppendLine(SuiteChecks.Clip(turn.Say, 300));
            foreach (var call in turn.Calls.OrderBy(c => c.Order))
                text.Append("  ").Append(call.Tool).Append(' ').Append(SuiteChecks.Clip(call.Arguments, 200))
                    .Append(call.Failed ? " [failed]" : "").Append(" -> ").AppendLine(SuiteChecks.Clip(call.Result, 260));
            foreach (var ask in turn.Asks)
                text.Append("  asked ").Append(ask.Tool).Append(": ").Append(SuiteChecks.Clip(ask.Title, 200)).Append(" -> ").AppendLine(ask.Reply);
            foreach (var question in turn.Questions)
                text.Append("  question: ").Append(question.Question).Append(" [").Append(string.Join(" | ", question.Options)).AppendLine("]");
            if (turn.Error is not null)
                text.Append("  error: ").AppendLine(turn.Error);
            text.Append("reply: ").AppendLine(SuiteChecks.Clip(turn.Reply, 600));
        }

        foreach (var change in outcome.Changes)
            text.Append("changed ").Append(change.Kind).Append(": ").AppendLine(change.Text);
        return text.ToString();
    }

    /// <summary>A case id as a file name: anything but letters, digits, '-', '_' and '.' becomes '_'.</summary>
    public static string FileName(string id) =>
        string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    private static string Share(int part, int whole) => whole > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({100.0 * part / whole:0}%)") : "";

    private static double Percentile(IReadOnlyList<double> sorted, double p) =>
        sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
}
