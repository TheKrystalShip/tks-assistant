using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// <c>read_result</c>: reads on in a tool result of the running turn that was cut to fit the context. The loop
/// answers it from the results it holds whole, so no dispatcher sees the call.
/// </summary>
public static class ReadResultTool
{
    public const string Name = "read_result";

    /// <summary>The tool as the model is offered it.</summary>
    public static LlmToolDefinition Definition { get; } = new(
        new Tool(Name),
        "Fails when no result of this turn has the call_id.\n"
        + "Reads on in a tool result that was cut short: a cut result ends with a note naming its call_id and the "
        + "line to read from.\n"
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

    /// <summary>The answer to <paramref name="call"/> from <paramref name="results"/>, the turn's results by call id.</summary>
    internal static ToolOutput Read(LlmToolCall call, IReadOnlyDictionary<string, HeldResult> results)
    {
        var id = call.GetString("call_id")?.Trim() ?? "";
        if (!results.TryGetValue(id, out var held))
            return ToolOutput.Failure(results.Count == 0
                ? $"No result of this turn has call_id \"{id}\"; this turn has no results to read yet."
                : $"No result of this turn has call_id \"{id}\". The results of this turn are: "
                  + string.Join(", ", results.Keys.Select(k => $"\"{k}\"")) + ".");

        var offset = call.GetInt("offset") ?? 1;
        var lines = call.GetInt("limit");
        return new ToolOutput(ToolResultText.Page(held.Text, offset, lines, held.Limit, id));
    }
}

/// <summary>A result of the running turn, whole, and the characters of it the model reads at a time.</summary>
internal readonly record struct HeldResult(string Text, int Limit);
