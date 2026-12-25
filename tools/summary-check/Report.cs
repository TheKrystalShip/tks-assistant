namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>The figures of runs, a column a way and a line a kind of question.</summary>
internal static class Report
{
    // What a question counts for: only one the model answers from the whole conversation says anything of a summary.
    private const int ControlNeeds = 2;

    public static void Print(TestSet set, IReadOnlyList<Run> runs, IReadOnlyList<ByHand> byHand)
    {
        // An answer that names the old value beside the new one is right by its patterns, and one that a person read is what they say.
        bool Right(Run run, Question question) =>
            run.Rows.FirstOrDefault(r => r.Id == question.Id) is { } row
            && (byHand.FirstOrDefault(h => h.Run == $"{run.Way}-{run.Seed}" && h.Id == question.Id)?.Right ?? TestSet.Holds(question, row.Answer));
        bool OldValue(Run run, Question question) =>
            run.Rows.FirstOrDefault(r => r.Id == question.Id) is { } row
            && System.Text.RegularExpressions.Regex.IsMatch(row.Answer, question.Old!, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string Counts(IEnumerable<Run> of, IReadOnlyList<Question> questions) => string.Join(", ", of.Select(r => questions.Count(q => Right(r, q))));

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
        if (counted.Where(q => q.Old is not null).ToList() is { Count: > 0 } corrected)
            Console.WriteLine($"| the old value given as fact, {corrected.Count} | {string.Join(" | ", ways.Select(w => string.Join(", ", w.Select(r => corrected.Count(q => !Right(r, q) && OldValue(r, q))))))} |");
        var older = counted.Where(q => q.Turns.All(n => n <= set.Conversations.Single(c => c.Id == q.Conversation).Older)).ToList();
        Console.WriteLine($"| answered in the older half, {older.Count} | {string.Join(" | ", ways.Select(w => Counts(w, older)))} |");
        Console.WriteLine($"| in the newer half, {counted.Count - older.Count} | {string.Join(" | ", ways.Select(w => Counts(w, [.. counted.Except(older)])))} |");
        foreach (var conversation in counted.GroupBy(q => q.Conversation))
            Console.WriteLine($"| {conversation.Key}, {conversation.Count()} | {string.Join(" | ", ways.Select(w => Counts(w, conversation.ToList())))} |");
        Console.WriteLine($"| **all, {counted.Count}** | {string.Join(" | ", ways.Select(w => $"**{Counts(w, counted)}**"))} |");

        Console.WriteLine();
        foreach (var way in ways.Where(w => w.Any(r => r.Folds.Any(f => f.Summary is not null))))
        {
            var folds = way.SelectMany(r => r.Folds).Where(f => f.Served.Count > 0).ToList();
            Console.WriteLine(
                $"{way.Key}: a summary read {Median(folds.Select(f => f.Served.Sum(s => (double)s.Read))):N0} tokens and held {Median(folds.Select(f => f.Served.Sum(s => (double)s.Held))):N0}, "
                + $"wrote {Median(folds.Select(f => f.Served.Sum(s => (double)s.Written))):N0}, in {Median(folds.Select(f => f.Served.Sum(s => s.Seconds))):N1} s at the median.");
            Console.WriteLine(
                $"  The next turn read {Median(folds.Select(f => (double)f.Next![0].Read)):N0} tokens and held {Median(folds.Select(f => (double)f.Next![0].Held)):N0}, "
                + $"in {Median(folds.Select(f => f.Next![0].ReadMs / 1000)):N1} s. Together, summary and reading: {Median(folds.Select(Together)):N1} s at the median, {folds.Sum(Together):N0} s in all.");
        }

        foreach (var read in byHand)
            Console.WriteLine($"{read.Run} {read.Id} read by hand as {(read.Right ? "right" : "wrong")}: {read.Why}");
        foreach (var way in ways)
            foreach (var question in counted)
                foreach (var (seed, row) in way.Select(r => (r.Seed, r.Rows.FirstOrDefault(x => x.Id == question.Id))))
                    if (row is not null && TestSet.Verdict(question, row.Answer) is not "right" and var verdict && byHand.All(h => h.Run != $"{way.Key}-{seed}" || h.Id != question.Id))
                        Console.WriteLine($"{way.Key}-{seed} {question.Id} {verdict}: {question.Ask} -> {row.Answer.ReplaceLineEndings(" ")} (right: {question.Said})");
    }

    // What a person or the card waits for: the summary's requests, and what the turn after them reads before its first word.
    private static double Together(Fold fold) => fold.Served.Sum(s => s.Seconds) + (fold.Next![0].ReadMs / 1000);

    /// <summary>The figures of long turns, a line a mark.</summary>
    public static void Print(IReadOnlyList<LongRun> runs)
    {
        Console.WriteLine();
        Console.WriteLine("| Mark, seed | Long turn: requests | text changed above | tokens read | held | seconds | Turns after it: text changed above | tokens read | seconds | right | of the cleared: read back, fetched again |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var run in runs.OrderByDescending(r => r.Mark).ThenBy(r => r.Seed))
        {
            var turn = run.Steps.Where(s => s.Turn == 0).ToList();
            var after = run.Steps.Where(s => s.Turn > 0).ToList();
            var cleared = run.Asked.Where(a => a.Cleared).ToList();
            Console.WriteLine(FormattableString.Invariant(
                $"| {run.Mark}, {run.Seed} | {turn.Count} | {turn.Skip(1).Count(s => !s.Extends)} | {turn.Sum(s => s.Served.Read):N0} | {turn.Sum(s => s.Served.Held):N0} | {turn.Sum(s => s.Served.Seconds):N0} | {after.Count(s => !s.Extends)} of {after.Count} | {after.Sum(s => s.Served.Read):N0} | {after.Sum(s => s.Served.Seconds):N0} | {run.Asked.Count(a => a.Verdict == "right")} of {run.Asked.Count} | {cleared.Count}: {cleared.Count(a => a.ReadBack)}, {cleared.Count(a => a.FetchedAgain)} |"));
        }
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
