using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// <c>read_result</c>: reads on in a tool result that was cut to fit the context, or cleared from it. The loop
/// answers it from the results it holds whole, the running turn's and the conversation's recorded ones, so no
/// dispatcher sees the call.
/// </summary>
public static class ReadResultTool
{
    public const string Name = "read_result";

    /// <summary>The tool as the model is offered it.</summary>
    public static LlmToolDefinition Definition { get; } = new(
        new Tool(Name),
        "Fails when no result has the call_id.\n"
        + "Reads on in a tool result that was cut short or cleared: a cut result ends with a note naming its call_id "
        + "and the line to read from, and a cleared one names its call_id.\n"
        + "offset: the first line to read, from 1. limit: how many lines; as many as fit when left out.",
        [
            new LlmToolParameter("call_id", "The call_id the note names."),
            new LlmToolParameter("offset", "The first line to read, from 1.", Required: false, Type: "integer"),
            new LlmToolParameter("limit", "How many lines to read.", Required: false, Type: "integer"),
        ])
    {
        Title = "Read more of {call_id}",
        Kind = ToolKinds.Read,
    };

    /// <summary>The call id <paramref name="call"/> names.</summary>
    internal static string CallId(LlmToolCall call) => call.GetString("call_id")?.Trim() ?? "";

    /// <summary>
    /// The answer to <paramref name="call"/>: a page of <paramref name="found"/>, the result its call id names, or
    /// a failure naming the calls the conversation holds (<paramref name="known"/>, by id with their tool) when
    /// there is none.
    /// </summary>
    internal static ToolOutput Read(
        LlmToolCall call, HeldResult? found, IReadOnlyCollection<(string Id, string Tool)> known)
    {
        var id = CallId(call);
        if (found is not { } held)
            return ToolOutput.Failure(known.Count == 0
                ? $"No result has call_id \"{id}\"; the conversation has no results to read yet."
                : $"No result has call_id \"{id}\". The results that can be read are: "
                  + string.Join(", ", known.Select(k => $"\"{k.Id}\" ({k.Tool})")) + ".");

        var offset = call.GetInt("offset") ?? 1;
        var lines = call.GetInt("limit");
        return new ToolOutput(ToolResultText.Page(held.Text, offset, lines, held.Limit, id));
    }
}

/// <summary>A result of the running turn, whole, and the characters of it the model reads at a time.</summary>
internal readonly record struct HeldResult(string Text, int Limit);
