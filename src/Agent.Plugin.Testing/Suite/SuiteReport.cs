using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>The numbers a run is judged by, as a port compares them before and after.</summary>
public sealed record SuiteSummary(
    int CasesRun, int Skipped, int Passed, int ToolChoiceCases, int ToolChoiceRight,
    double? MedianSeconds, double? P90Seconds, int? MedianPromptTokens, int? P90PromptTokens);

/// <summary>Writes a run: one transcript file per case, a summary and a report a person reads.</summary>
public static class SuiteReport
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The numbers of a run.</summary>
    public static SuiteSummary Summarize(IReadOnlyList<CaseOutcome> outcomes)
    {
        var ran = outcomes.Where(o => !o.Skipped).ToArray();
        var times = ran.SelectMany(o => o.Turns).Where(t => t.Error is null).Select(t => t.Seconds).Order().ToArray();
        var tokens = ran.SelectMany(o => o.Turns).Where(t => t.PromptTokens is not null).Select(t => t.PromptTokens!.Value).Order().ToArray();
        var choosing = ran.Where(o => o.ToolChoice is not null).ToArray();
        return new SuiteSummary(
            ran.Length, outcomes.Count - ran.Length, ran.Count(o => o.Passed), choosing.Length, choosing.Count(o => o.ToolChoice == true),
            times.Length > 0 ? Percentile(times, 0.5) : null, times.Length > 0 ? Percentile(times, 0.9) : null,
            tokens.Length > 0 ? (int)Percentile(tokens, 0.5) : null, tokens.Length > 0 ? (int)Percentile(tokens, 0.9) : null);
    }

    /// <summary>Writes <c>report.md</c>, <c>summary.json</c> and a transcript per case into <paramref name="directory"/>; returns the report.</summary>
    public static string Write(string directory, string label, IReadOnlyList<CaseOutcome> outcomes, DateTimeOffset started)
    {
        Directory.CreateDirectory(directory);
        foreach (var outcome in outcomes)
            File.WriteAllText(Path.Combine(directory, outcome.Id + ".json"), Transcript(outcome));

        var summary = Summarize(outcomes);
        File.WriteAllText(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize(summary, Pretty));
        var markdown = Markdown(label, outcomes, started, summary);
        File.WriteAllText(Path.Combine(directory, "report.md"), markdown);
        return markdown;
    }

    private static string Transcript(CaseOutcome outcome)
    {
        var node = new JsonObject
        {
            ["id"] = outcome.Id,
            ["group"] = outcome.Group,
            ["passed"] = outcome.Passed,
            ["skipped"] = outcome.Skipped,
            ["failures"] = new JsonArray([.. outcome.Failures.Select(f => (JsonNode?)JsonValue.Create(f))]),
            ["turns"] = new JsonArray([.. outcome.Turns.Select(t => (JsonNode?)new JsonObject
            {
                ["prompt"] = t.Prompt,
                ["seconds"] = Math.Round(t.Seconds, 1),
                ["promptTokens"] = t.PromptTokens,
                ["cachedTokens"] = t.CachedTokens,
                ["responseTokens"] = t.ResponseTokens,
                ["reply"] = t.Text,
                ["error"] = t.Error,
                ["frames"] = new JsonArray([.. t.Frames.Where(f => f.Event != "text.delta").Select(f => (JsonNode?)new JsonObject
                {
                    ["event"] = f.Event,
                    ["at"] = Math.Round(f.At, 2),
                    ["data"] = f.Data.DeepClone(),
                })]),
            })]),
        };
        return node.ToJsonString(Pretty);
    }

    private static string Markdown(string label, IReadOnlyList<CaseOutcome> outcomes, DateTimeOffset started, SuiteSummary summary)
    {
        var ran = outcomes.Where(o => !o.Skipped).ToArray();
        var text = new StringBuilder();
        text.AppendLine($"# {label}").AppendLine();
        text.AppendLine($"Started {started:yyyy-MM-dd HH:mm} UTC.").AppendLine();
        text.AppendLine($"- Cases run: {summary.CasesRun}; skipped: {summary.Skipped}");
        text.AppendLine($"- Pass rate: {summary.Passed}/{summary.CasesRun}" + (summary.CasesRun > 0 ? $" ({100.0 * summary.Passed / summary.CasesRun:0}%)" : ""));
        text.AppendLine($"- Tool-choice accuracy: {summary.ToolChoiceRight}/{summary.ToolChoiceCases}"
            + (summary.ToolChoiceCases > 0 ? $" ({100.0 * summary.ToolChoiceRight / summary.ToolChoiceCases:0}%)" : "")
            + " (cases that name the tools to call, to avoid, to stage, the cards to carry or the skill to load)");
        if (summary.MedianSeconds is { } median)
            text.AppendLine($"- Turn time: median {median:0.0} s, p90 {summary.P90Seconds:0.0} s, over {ran.SelectMany(o => o.Turns).Count(t => t.Error is null)} turns");
        if (summary.MedianPromptTokens is { } tokens)
            text.AppendLine($"- Prompt tokens of the closing request: median {tokens}, p90 {summary.P90PromptTokens}");
        text.AppendLine();

        text.AppendLine("| Case | Group | Result | Tool choice | Turns | Seconds | Prompt tokens | Tools |");
        text.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var o in outcomes)
        {
            var result = o.Skipped ? "skipped" : o.Passed ? "pass" : "FAIL";
            var choice = o.ToolChoice is null ? "-" : o.ToolChoice == true ? "ok" : "wrong";
            var tools = string.Join(", ", o.Turns.SelectMany(t => t.Calls).OrderBy(c => c.At).Select(c => c.Tool));
            var prompt = string.Join("/", o.Turns.Select(t => t.PromptTokens?.ToString(CultureInfo.InvariantCulture) ?? "-"));
            text.AppendLine($"| {o.Id} | {o.Group} | {result} | {choice} | {o.Turns.Count} | {o.Seconds:0.0} | {prompt} | {tools} |");
        }

        text.AppendLine();
        foreach (var o in outcomes.Where(o => o.Skipped))
            text.AppendLine($"Skipped {o.Id}: {o.SkipReason}");

        var errors = ran
            .SelectMany(o => o.Turns.SelectMany(t => t.Calls).Where(c => c.IsError).Select(c => (o.Id, Call: c)))
            .ToArray();
        if (errors.Length > 0)
        {
            text.AppendLine().AppendLine("## Tool calls that came back as errors").AppendLine();
            foreach (var (id, call) in errors)
                text.AppendLine($"- {id}: {call.Tool} {call.Arguments?.ToJsonString() ?? ""} -> {call.Summary.ReplaceLineEndings(" ")[..Math.Min(call.Summary.Length, 200)]}");
        }

        var failed = ran.Where(o => !o.Passed).ToArray();
        if (failed.Length > 0)
        {
            text.AppendLine().AppendLine("## Failures").AppendLine();
            foreach (var o in failed)
            {
                text.AppendLine($"### {o.Id} ({o.Group}): {o.Title}").AppendLine();
                foreach (var failure in o.Failures)
                    text.AppendLine($"- {failure}");
                text.AppendLine().AppendLine("```").Append(SuiteRunner.Transcript(o)).AppendLine("```").AppendLine();
            }
        }

        return text.ToString();
    }

    private static double Percentile(IReadOnlyList<double> sorted, double p) =>
        sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

    private static double Percentile(IReadOnlyList<int> sorted, double p) =>
        sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];
}
