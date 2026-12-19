using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// What a tool that asked the person a question keeps with its call (<c>ToolAsk.Resume</c>): the server's sealed request
/// state, the input request the question answers, and the fields of its form, so the person's answers go back as the
/// elicitation's content.
/// </summary>
internal sealed record QuestionResume
{
    public string? RequestState { get; init; }

    public string InputKey { get; init; } = "";

    public QuestionField[] Fields { get; init; } = [];
}

/// <summary>One property of a question's form, as the question card was drawn from it.</summary>
internal sealed record QuestionField
{
    /// <summary>The property's key in the elicitation's content.</summary>
    public string Key { get; init; } = "";

    /// <summary>The property's title, which is the question.</summary>
    public string Title { get; init; } = "";

    /// <summary><c>single</c>, <c>multiple</c> or <c>text</c>.</summary>
    public string Kind { get; init; } = "text";

    /// <summary>The options of a choice: the value the tool reads back and the title the person read.</summary>
    public QuestionChoice[] Options { get; init; } = [];
}

internal sealed record QuestionChoice
{
    public string Value { get; init; } = "";

    public string Title { get; init; } = "";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QuestionResume))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class AssistantJsonContext : JsonSerializerContext;
