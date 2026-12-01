using System.Text.Json;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>One option of a choice, the value a tool reads back and the title a person reads.</summary>
public sealed record QuestionOption(string Value, string Title);

/// <summary>
/// One property of a question, kept to what the chat's question card draws: a single choice, a multiple choice or
/// free text. The title is the question.
/// </summary>
public abstract record QuestionField(string Key, string Title);

/// <summary>A single choice among two to six options.</summary>
public sealed record ChoiceQuestion(string Key, string Title, IReadOnlyList<QuestionOption> Options) : QuestionField(Key, Title);

/// <summary>A multiple choice among two to six options.</summary>
public sealed record MultiChoiceQuestion(string Key, string Title, IReadOnlyList<QuestionOption> Options) : QuestionField(Key, Title);

/// <summary>Free text. Never a secret.</summary>
public sealed record TextQuestion(string Key, string Title) : QuestionField(Key, Title);

/// <summary>What a person answered a question with.</summary>
public sealed class QuestionAnswer
{
    private readonly IReadOnlyDictionary<string, JsonElement> _values;

    internal QuestionAnswer(IReadOnlyDictionary<string, JsonElement> values) => _values = values;

    /// <summary>The text of a <see cref="TextQuestion"/>, or null when it was left out.</summary>
    public string? Text(string key) => String(key);

    /// <summary>The value of the option picked for a <see cref="ChoiceQuestion"/>, or null when none was.</summary>
    public string? Choice(string key) => String(key);

    /// <summary>The values of the options picked for a <see cref="MultiChoiceQuestion"/>.</summary>
    public IReadOnlyList<string> Choices(string key)
    {
        if (!_values.TryGetValue(key, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)];
    }

    private string? String(string key) =>
        _values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal static class QuestionLimits
{
    public const int MinFields = 1;
    public const int MaxFields = 4;
    public const int MinOptions = 2;
    public const int MaxOptions = 6;

    /// <summary>Throws when a question is more than the chat's question card draws.</summary>
    public static void Check(string message, IReadOnlyList<QuestionField> fields)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("A question needs a message.", nameof(message));
        if (fields.Count is < MinFields or > MaxFields)
            throw new ArgumentException($"A question has {MinFields} to {MaxFields} properties, not {fields.Count}.", nameof(fields));
        if (fields.Select(f => f.Key).Distinct(StringComparer.Ordinal).Count() != fields.Count)
            throw new ArgumentException("The properties of a question have distinct keys.", nameof(fields));

        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field.Key) || string.IsNullOrWhiteSpace(field.Title))
                throw new ArgumentException("Every property of a question has a key and a title: the title is the question.", nameof(fields));

            var options = field switch
            {
                ChoiceQuestion c => c.Options,
                MultiChoiceQuestion m => m.Options,
                _ => null,
            };
            if (options is null)
                continue;
            if (options.Count is < MinOptions or > MaxOptions)
                throw new ArgumentException($"The choice '{field.Key}' has {MinOptions} to {MaxOptions} options, not {options.Count}.", nameof(fields));
            if (options.Any(o => string.IsNullOrWhiteSpace(o.Value) || string.IsNullOrWhiteSpace(o.Title))
                || options.Select(o => o.Value).Distinct(StringComparer.Ordinal).Count() != options.Count)
                throw new ArgumentException($"The options of '{field.Key}' each have a distinct value and a title.", nameof(fields));
        }
    }
}
