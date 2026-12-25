namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>The figures of runs, a column a way and a line a kind of question.</summary>
internal static class Report
{
    // What a question counts for: only one the model answers from the whole conversation says anything of a summary.
    private const int ControlNeeds = 2;

    public static void Print(TestSet set, IReadOnlyList<Run> runs)
    {
        var ways = runs.GroupBy(r => r.Way).OrderByDescending(g => g.Key == "whole").ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        var control = ways.FirstOrDefault(g => g.Key == "whole")?.ToList();
        var counted = set.Questions.Where(q => control is null || control.Count(r => Right(r, q)) >= Math.Min(ControlNeeds, control.Count)).ToList();
        Console.WriteLine($"{counted.Count} of {set.Questions.Count} questions count: the ones the whole conversation answers.");
        if (counted.Count < set.Questions.Count)
            Console.WriteLine("Not counted: " + string.Join(", ", set.Questions.Except(counted).Select(q => q.Id)));

        Console.WriteLine();
        Console.WriteLine($"| Of the questions that count | {string.Join(" | ", ways.Select(w => $"{w.Key}, seeds {string.Join(", ", w.Select(r => r.Seed))}"))} |");
        Console.WriteLine($"|---|{string.Concat(ways.Select(_ => "---|"))}");
        foreach (var kind in counted.GroupBy(q => q.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"| {kind.Key}, {kind.Count()} | {string.Join(" | ", ways.Select(w => Counts(w, kind.ToList())))} |");
        Console.WriteLine($"| **all, {counted.Count}** | {string.Join(" | ", ways.Select(w => $"**{Counts(w, counted)}**"))} |");

        Console.WriteLine();
        foreach (var way in ways.Where(w => w.Any(r => r.Folds.Any(f => f.Summary is not null))))
        {
            var folds = way.SelectMany(r => r.Folds).Where(f => f.Served.Count > 0).ToList();
            Console.WriteLine(
                $"{way.Key}: a summary read {Median(folds.Select(f => f.Served.Sum(s => (double)s.Read))):N0} tokens and held {Median(folds.Select(f => f.Served.Sum(s => (double)s.Held))):N0}, "
                + $"wrote {Median(folds.Select(f => f.Served.Sum(s => (double)s.Written))):N0}, in {Median(folds.Select(f => f.Served.Sum(s => s.Seconds))):N1} s at the median.");
        }

        foreach (var way in ways)
            foreach (var question in counted)
                foreach (var row in way.Select(r => (r.Seed, Row: r.Rows.FirstOrDefault(x => x.Id == question.Id))).Where(x => x.Row is { Verdict: not "right" }))
                    Console.WriteLine($"{way.Key}-{row.Seed} {question.Id} {row.Row!.Verdict}: {question.Ask} -> {row.Row.Answer.ReplaceLineEndings(" ")} (right: {question.Said})");
    }

    private static string Counts(IEnumerable<Run> runs, IReadOnlyList<Question> questions) =>
        string.Join(", ", runs.Select(r => questions.Count(q => Right(r, q))));

    // An answer that names the old value beside the new one is right: `look` only sends a reader to it.
    private static bool Right(Run run, Question question) =>
        run.Rows.FirstOrDefault(r => r.Id == question.Id) is { Verdict: "right" or "look" };

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
