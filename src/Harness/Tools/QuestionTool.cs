using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The base tool <c>ask_question</c>: reads the questions the model put, refuses a set that is out of
/// bounds with a message the model can act on, sends the accepted set to the person as a
/// <c>question</c> frame and ends the turn. The person's answer is their next message.
/// </summary>
internal static class QuestionTool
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
        "question":{"type":"string","description":"The complete question."},
        "header":{"type":"string","description":"A label of a few words, at most {{{{MaxHeaderChars}}}} characters."},
        "options":{"type":"array","minItems":{{{{MinOptions}}}},"maxItems":{{{{MaxOptions}}}},"description":"{{{{MinOptions}}}} to {{{{MaxOptions}}}} choices.","items":{"type":"object","properties":{
        "label":{"type":"string","description":"The choice in 1 to 5 words, at most {{{{MaxLabelChars}}}} characters."},
        "description":{"type":"string","description":"What the choice means."}},"required":["label"]}},
        "multiple":{"type":"boolean","description":"Allow more than one pick. Default false."},
        "custom":{"type":"boolean","description":"Allow a written answer. Default true."}},
        "required":["question","options"]}}},"required":["questions"]}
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
                $"ask_question sent nothing: {string.Join("; ", problems)}. Fix the questions and call it again.");

        if (!publish(asked))
            return ToolOutput.Failure("ask_question could not reach the person; the turn has ended.");

        return new ToolOutput(Summary(asked), Terminate: true, EndsTurn: true);
    }

    private static readonly string[] QuestionFields = ["question", "header", "options", "multiple", "custom"];
    private static readonly string[] OptionFields = ["label", "description"];

    // A field the schema does not name is refused rather than ignored: "multi" read as nothing would send a
    // single choice where the model meant several, and nobody would be told.
    private static void Unknown(JsonElement item, string[] fields, string where, List<string> problems)
    {
        foreach (var property in item.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal))
                problems.Add($"{where} has a field \"{property.Name}\" ask_question does not take; its fields are {string.Join(", ", fields)}");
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
            if (text.Length == 0)
                problems.Add($"question {index} has no question text");
            if (header is not null && header.Length > MaxHeaderChars)
                problems.Add($"question {index} has a header of {header.Length} characters; at most {MaxHeaderChars}");

            var options = ReadOptions(item, index, problems);
            asked.Add(new AskedQuestion
            {
                Question = text,
                Header = string.IsNullOrEmpty(header) ? null : header,
                Options = options,
                Multiple = Flag(item, "multiple", false),
                Custom = Flag(item, "custom", true),
            });
        }

        return asked;
    }

    private static List<QuestionOption> ReadOptions(JsonElement question, int index, List<string> problems)
    {
        var options = new List<QuestionOption>();
        if (!question.TryGetProperty("options", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            problems.Add($"question {index} needs a list of {MinOptions} to {MaxOptions} options");
            return options;
        }

        var count = list.GetArrayLength();
        if (count is < MinOptions or > MaxOptions)
            problems.Add($"question {index} has {count} options; give {MinOptions} to {MaxOptions}");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var entry in list.EnumerateArray())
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

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : "";

    private static bool Flag(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    // What the model reads now and on every later turn that replays the call: the questions themselves,
    // so the person's answers in their next message have something to refer to.
    private static string Summary(IReadOnlyList<AskedQuestion> asked)
    {
        var lines = asked.Select((q, i) =>
            $"{i + 1}. {q.Header ?? q.Question} ({(q.Multiple ? "any number" : "one")}): "
            + string.Join(" | ", q.Options.Select(o => o.Label)));
        return "Asked the person; the turn ends here and their answers arrive as their next message.\n"
               + string.Join('\n', lines);
    }
}
