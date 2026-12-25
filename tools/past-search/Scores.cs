using System.Globalization;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>How a way did over some questions.</summary>
internal sealed record Tally(int Questions, int First, int Three, int ConversationThree, int Never, int Offered)
{
    /// <summary>
    /// Counts over <paramref name="questions"/>. A turn whose score is under <paramref name="threshold"/> is not offered.
    /// </summary>
    public static Tally Of(IReadOnlyDictionary<string, Row> rows, IEnumerable<Question> questions, double threshold = double.MinValue)
    {
        int asked = 0, first = 0, three = 0, conversation = 0, never = 0, offered = 0;
        foreach (var question in questions)
        {
            var found = rows[question.Id].Found.Where(f => f.Score >= threshold).Select(f => f.Turn).ToList();
            if (!question.Answerable)
            {
                never++;
                offered += found.Count > 0 ? 1 : 0;
                continue;
            }

            asked++;
            first += found.Count > 0 && question.Answers!.Contains(found[0]) ? 1 : 0;
            three += found.Take(3).Any(question.Answers!.Contains) ? 1 : 0;
            // Each conversation stands once, at the place of its best turn.
            conversation += found.Select(Conversation).Distinct().Take(3).Any(c => question.Answers!.Any(a => Conversation(a) == c)) ? 1 : 0;
        }

        return new Tally(asked, first, three, conversation, never, offered);
    }

    public static string Conversation(string turn) => turn[..turn.IndexOf('.', StringComparison.Ordinal)];

    /// <summary>
    /// The threshold that does best on the half that chooses: the most questions answered among the first three, as a share,
    /// less the share of the unanswered ones that are offered something. The middle of the widest such stretch is taken.
    /// </summary>
    public static double Choose(IReadOnlyDictionary<string, Row> rows, IReadOnlyList<Question> questions)
    {
        var half = questions.Where(q => q.Chooses).ToList();
        var scores = half.SelectMany(q => rows[q.Id].Found.Select(f => f.Score)).Distinct().Order().ToList();
        var marks = scores.Zip(scores.Skip(1), (a, b) => (a + b) / 2).Prepend(scores[0] - 1e-6).ToList();
        var worth = marks.Select(m => Tally.Of(rows, half, m)).Select(t => (double)t.Three / t.Questions - (double)t.Offered / t.Never).ToList();
        var best = worth.Max();
        var (from, length) = (0, 0);
        for (var i = 0; i < worth.Count; i++)
        {
            var end = i;
            while (end < worth.Count && worth[end] >= best - 1e-9)
                end++;
            if (end - i > length)
                (from, length) = (i, end - i);
            i = Math.Max(i, end);
        }

        return (marks[from] + marks[from + length - 1]) / 2;
    }

    /// <summary>The value under which that share of the values lie.</summary>
    public static double Percentile(IEnumerable<double> values, double share)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? double.NaN : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(share * sorted.Count) - 1)];
    }

    public static string S(double value, string format = "0.00") => value.ToString(format, CultureInfo.InvariantCulture);
}
