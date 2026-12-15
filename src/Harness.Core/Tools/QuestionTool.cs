using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The base tool <c>question</c>: reads the questions the model put, refuses a set that is out of
/// bounds with a message the model can act on, sends the accepted set to the person as a
/// <c>question</c> frame and ends the turn. The person's answer is their next message.
/// </summary>
internal static partial class QuestionTool
{
    public const int MaxQuestions = 4;
    public const int MinOptions = 2;
    public const int MaxOptions = 6;
    public const int MaxHeaderChars = 30;
    public const int MaxLabelChars = 60;

    /// <summary>The JSON Schema of the tool's arguments.</summary>
    public static string Schema =>
        $$$$"""
        {"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":{{{{MaxQuestions}}}},
        "description":"The questions, 1 to {{{{MaxQuestions}}}}.","items":{"type":"object","properties":{
        "question":{"type":"string","description":"The complete question, as you would ask it."},
        "header":{"type":"string","description":"Optional: a label of a few words, at most {{{{MaxHeaderChars}}}} characters."},
        "options":{"type":"array","maxItems":{{{{MaxOptions}}}},"description":"{{{{MinOptions}}}} to {{{{MaxOptions}}}} choices, or none for a question they answer in their own words.","items":{"type":"object","properties":{
        "label":{"type":"string","description":"The choice in 1 to 5 words, at most {{{{MaxLabelChars}}}} characters."},
        "description":{"type":"string","description":"What the choice means."}},"required":["label"]}},
        "multiple":{"type":"boolean","description":"Allow more than one pick. Default false."},
        "custom":{"type":"boolean","description":"Allow a written answer. Default true; always true without options."}}} }},"required":["questions"]}
        """;

    /// <summary>
    /// Asks the person. A set that breaks a bound returns a failure naming each fault and sends nothing;
    /// an accepted one is published and returns a result that ends the turn.
    /// </summary>
    public static ToolOutput Ask(LlmToolCall call, Func<IReadOnlyList<AskedQuestion>, bool> publish)
    {
        var problems = new List<string>();
        var asked = Read(call.Arguments, problems);
        if (problems.Count > 0)
            return ToolOutput.Failure(
                $"question sent nothing: {string.Join("; ", problems)}. Fix the questions and call it again.");

        if (!publish(asked))
            return ToolOutput.Failure("question could not reach the person; the turn has ended.");

        return new ToolOutput(Summary(asked), Terminate: true, EndsTurn: true);
    }

    /// <summary>
    /// The questions a recorded call of the tool put, read as the tool read them; null when the call put none (it was refused).
    /// </summary>
    public static IReadOnlyList<AskedQuestion>? AskedBy(JsonElement arguments)
    {
        var problems = new List<string>();
        var asked = Read(arguments, problems);
        return problems.Count == 0 && asked.Count > 0 ? asked : null;
    }

    private static readonly string[] QuestionFields = ["question", "header", "options", "multiple", "custom"];
    private static readonly string[] OptionFields = ["label", "description"];

    // A field the schema does not name is refused rather than ignored: "multi" read as nothing would send a
    // single choice where the model meant several, and nobody would be told.
    private static void Unknown(JsonElement item, string[] fields, string where, List<string> problems)
    {
        foreach (var property in item.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal))
                problems.Add($"{where} has a field \"{property.Name}\" question does not take; its fields are {string.Join(", ", fields)}");
    }

    private static List<AskedQuestion> Read(JsonElement arguments, List<string> problems)
    {
        var asked = new List<AskedQuestion>();
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
        {
            problems.Add("questions must be a list of 1 to " + MaxQuestions + " questions");
            return asked;
        }

        var count = questions.GetArrayLength();
        if (count is < 1 or > MaxQuestions)
            problems.Add($"there are {count} questions; ask 1 to {MaxQuestions}");

        var index = 0;
        foreach (var item in questions.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                problems.Add($"question {index} must be an object");
                continue;
            }

            Unknown(item, QuestionFields, $"question {index}", problems);
            var text = Text(item, "question");
            var header = Text(item, "header");
            // A question written as its label alone is asked as that label: a small model fills the short field
            // and leaves the long one out, and refusing it loses the whole set.
            if (text.Length == 0 && header.Length > 0)
                (text, header) = (header, "");
            if (text.Length == 0)
                problems.Add($"question {index} has no question text");
            if (header is not null && header.Length > MaxHeaderChars)
                problems.Add($"question {index} has a header of {header.Length} characters; at most {MaxHeaderChars}");

            var custom = Flag(item, "custom", true);
            var options = ReadOptions(item, index, custom, problems);
            asked.Add(new AskedQuestion
            {
                Question = text,
                Header = string.IsNullOrEmpty(header) ? null : header,
                Options = options,
                Multiple = options.Count > 0 && Flag(item, "multiple", false),
                // A question with no choices is answered in the person's own words.
                Custom = custom || options.Count == 0,
            });
        }

        return asked;
    }

    private static List<QuestionOption> ReadOptions(JsonElement question, int index, bool custom, List<string> problems)
    {
        var options = new List<QuestionOption>();
        if (!question.TryGetProperty("options", out var given) || given.ValueKind == JsonValueKind.Null)
            return options;
        if (given.ValueKind != JsonValueKind.Array)
        {
            problems.Add($"question {index} needs a list of {MinOptions} to {MaxOptions} options, or none");
            return options;
        }

        // A choice that only offers the person's own words is the written answer already offered beside the choices.
        var entries = given.EnumerateArray().ToList();
        var kept = custom ? entries.Where(e => !OffersOwnWords(e)).ToList() : entries;
        var list = kept.Count is 0 or >= MinOptions ? kept : entries;

        var count = list.Count;
        if (count is 1 or > MaxOptions)
            problems.Add($"question {index} has {count} options; give {MinOptions} to {MaxOptions}, or none for a question answered in their own words");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var entry in list)
        {
            position++;
            var label = entry.ValueKind == JsonValueKind.String ? entry.GetString()!.Trim() : Text(entry, "label");
            if (string.IsNullOrEmpty(label))
            {
                problems.Add($"option {position} of question {index} has no label");
                continue;
            }

            if (label.Length > MaxLabelChars)
                problems.Add($"option {position} of question {index} has a label of {label.Length} characters; at most {MaxLabelChars}");
            if (!seen.Add(label))
                problems.Add($"question {index} lists the option \"{label}\" twice");

            if (entry.ValueKind == JsonValueKind.Object)
                Unknown(entry, OptionFields, $"option {position} of question {index}", problems);
            var description = entry.ValueKind == JsonValueKind.Object ? Text(entry, "description") : null;
            options.Add(new QuestionOption { Label = label, Description = string.IsNullOrEmpty(description) ? null : description });
        }

        return options;
    }

    // "Other", "Something else (please specify)", "Type your own": a choice standing for a written answer.
    private static bool OffersOwnWords(JsonElement entry)
    {
        var label = entry.ValueKind == JsonValueKind.String ? entry.GetString()!.Trim() : Text(entry, "label");
        return OwnWords().IsMatch(label);
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(other|something else|none of (these|the above)|type your own|write your own|your own)\b.*$|\b(please specify|specify below)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex OwnWords();

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : "";

    private static bool Flag(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    /// <summary>
    /// The faults of a question set a plugin's tool put, in the bounds <c>question</c> holds its own to;
    /// empty when the set can be sent to the person.
    /// </summary>
    public static List<string> Check(IReadOnlyList<AskedQuestion> asked)
    {
        var problems = new List<string>();
        if (asked.Count is < 1 or > MaxQuestions)
            problems.Add($"there are {asked.Count} questions; ask 1 to {MaxQuestions}");

        for (var i = 0; i < asked.Count; i++)
        {
            var index = i + 1;
            var question = asked[i];
            if (string.IsNullOrWhiteSpace(question.Question))
                problems.Add($"question {index} has no question text");
            if (question.Header is { Length: > MaxHeaderChars })
                problems.Add($"question {index} has a header of {question.Header.Length} characters; at most {MaxHeaderChars}");

            var options = question.Options ?? [];
            if (options.Count is 1 or > MaxOptions)
                problems.Add($"question {index} has {options.Count} options; give {MinOptions} to {MaxOptions}, or none for a question answered in their own words");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var position = 1; position <= options.Count; position++)
            {
                var label = options[position - 1].Label?.Trim() ?? "";
                if (label.Length == 0)
                    problems.Add($"option {position} of question {index} has no label");
                else if (label.Length > MaxLabelChars)
                    problems.Add($"option {position} of question {index} has a label of {label.Length} characters; at most {MaxLabelChars}");
                else if (!seen.Add(label))
                    problems.Add($"question {index} lists the option \"{label}\" twice");
            }
        }

        return problems;
    }

    /// <summary>
    /// What the model reads of a question a plugin's tool put: that it was put and nothing has happened,
    /// then the questions themselves.
    /// </summary>
    public static string AskedByTool(string tool, IReadOnlyList<AskedQuestion> asked) =>
        ToolQuestion.AskedText(tool, Lines(asked));

    // What the model reads now and on every later turn that replays the call: the questions themselves,
    // so the person's answers in their next message have something to refer to.
    private static string Summary(IReadOnlyList<AskedQuestion> asked) =>
        "Asked the person; the turn ends here and their answers arrive as their next message.\n" + Lines(asked);

    private static string Lines(IReadOnlyList<AskedQuestion> asked) =>
        string.Join('\n', asked.Select((q, i) =>
            q.Options is { Count: > 0 } choices
                ? $"{i + 1}. {q.Header ?? q.Question} ({(q.Multiple ? "any number" : "one")}): " + string.Join(" | ", choices.Select(o => o.Label))
                : $"{i + 1}. {q.Header ?? q.Question} (in their own words)"));
}
