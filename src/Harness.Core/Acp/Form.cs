using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

/// <summary>The assistant's questions as a form, and what was filled in as its answers.</summary>
internal static class Form
{
    // The most an answer holds at the harness.
    private const int MostOfAnAnswer = 2000;

    /// <summary>A field for each question, and one more for words of the person's own where a question takes them.</summary>
    public static FormParams Of(string sessionId, string? callId, IReadOnlyList<AskedQuestion> questions)
    {
        var fields = new Dictionary<string, FormField>();
        var required = new List<string>();
        for (var i = 0; i < questions.Count; i++)
        {
            var question = questions[i];
            var options = question.Options.Select(o => new FormOption(o.Label, o.Label, o.Description)).ToList();
            var title = questions.Count == 1 ? question.Header : question.Question;
            fields[Key(i)] = question.Multiple
                ? new FormField("array", title, Items: new FormItems(options), MinItems: question.Custom ? null : 1)
                : new FormField("string", title, options);
            if (question.Custom)
                fields[OwnKey(i)] = new FormField("string", "In your own words", MaxLength: MostOfAnAnswer);
            else
                required.Add(Key(i));
        }

        return new FormParams(
            sessionId, callId, questions.Count == 1 ? questions[0].Question : $"{questions.Count} questions", new FormSchema(fields, required.Count == 0 ? null : required));
    }

    /// <summary>What the person answered; null when they filled in nothing.</summary>
    public static IReadOnlyList<QuestionAnswer>? Read(IReadOnlyList<AskedQuestion> questions, IReadOnlyDictionary<string, FormValue>? content)
    {
        var answers = new List<QuestionAnswer>();
        var any = false;
        for (var i = 0; i < questions.Count; i++)
        {
            var question = questions[i];
            var picked = content?.GetValueOrDefault(Key(i))?.Texts ?? [];
            // Only what was offered was picked, in the order it was shown.
            var labels = question.Options.Select(o => o.Label).Where(picked.Contains).ToList();
            var own = question.Custom ? content?.GetValueOrDefault(OwnKey(i))?.Texts.FirstOrDefault()?.Trim() : null;
            if (own is { Length: > MostOfAnAnswer })
                own = own[..MostOfAnAnswer];
            var answered = labels.Count > 0 || !string.IsNullOrEmpty(own);
            any |= answered;
            answers.Add(new QuestionAnswer
            {
                Question = question.Question, Header = question.Header, Labels = labels, Text = answered ? (string.IsNullOrEmpty(own) ? null : own) : "No answer",
            });
        }

        return any ? answers : null;
    }

    /// <summary>A message as the answer to a question: one of its options, or words of the person's own.</summary>
    public static QuestionAnswer Answer(AskedQuestion asked, string text)
    {
        var option = asked.Options.FirstOrDefault(o => string.Equals(o.Label, text.Trim(), StringComparison.OrdinalIgnoreCase));
        return new QuestionAnswer
        {
            Question = asked.Question,
            Header = asked.Header,
            Labels = option is null ? [] : [option.Label],
            Text = option is null ? text : null,
        };
    }

    private static string Key(int i) => $"q{i + 1}";

    private static string OwnKey(int i) => $"q{i + 1}_own";
}
