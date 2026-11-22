using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The user message of a turn that carries answers to the questions the previous turn asked: the
/// prompt, then one line in a fixed form, <c>Answers: &lt;header or question&gt;: &lt;label&gt;, &lt;label&gt;, &lt;text&gt;; ...</c>.
/// The same request always renders the same text.
/// </summary>
internal static class AnswerText
{
    public const int MaxAnswers = QuestionTool.MaxQuestions;
    public const int MaxLabels = QuestionTool.MaxOptions;
    public const int MaxTextChars = 2000;
    public const int MaxNameChars = 400;

    /// <summary>The message the model reads for <paramref name="prompt"/> and <paramref name="answers"/>.</summary>
    public static string Of(string prompt, IReadOnlyList<QuestionAnswer>? answers)
    {
        var text = prompt.Trim();
        if (answers is not { Count: > 0 })
            return text;

        var line = "Answers: " + string.Join("; ", answers.Select(Render));
        return text.Length == 0 ? line : text + "\n\n" + line;
    }

    /// <summary>The faults of <paramref name="answers"/>; empty when they can be rendered.</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<QuestionAnswer>? answers)
    {
        if (answers is not { Count: > 0 })
            yield break;

        if (answers.Count > MaxAnswers)
            yield return $"answers holds at most {MaxAnswers} entries";

        for (var i = 0; i < answers.Count; i++)
        {
            var answer = answers[i];
            if (answer is null || Name(answer).Length == 0)
                yield return $"answers[{i}] needs a question or a header";
            else if (Name(answer).Length > MaxNameChars)
                yield return $"answers[{i}] names its question in more than {MaxNameChars} characters";
            else if ((answer.Labels?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(answer.Text))
                yield return $"answers[{i}] needs a label or text";
            else if ((answer.Labels?.Count ?? 0) > MaxLabels)
                yield return $"answers[{i}] holds at most {MaxLabels} labels";
            else if (answer.Text is { Length: > MaxTextChars })
                yield return $"answers[{i}].text is at most {MaxTextChars} characters";
        }
    }

    private static string Render(QuestionAnswer answer)
    {
        var parts = (answer.Labels ?? []).Select(One).Where(l => l.Length > 0).ToList();
        if (!string.IsNullOrWhiteSpace(answer.Text))
            parts.Add(One(answer.Text));
        return Name(answer) + ": " + string.Join(", ", parts);
    }

    private static string Name(QuestionAnswer answer) =>
        One(!string.IsNullOrWhiteSpace(answer.Header) ? answer.Header : answer.Question);

    // One line, so a value cannot start another answer or another message.
    private static string One(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
