using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// A tool call after repair: the call to dispatch (its name and arguments as repaired), the offered
/// tool it resolved to, and — when it must not be dispatched — the result the model is answered with.
/// <see cref="Sent"/> is the call as the model wrote it when that is another call, a <see cref="ToolBridge"/> call: what
/// the model reads back in its place, with the result under its name.
/// </summary>
internal readonly record struct PreparedCall(LlmToolCall Call, LlmToolDefinition? Tool, string? Refusal, LlmToolCall? Sent = null);

/// <summary>
/// Turns what a model asked for into what the loop dispatches. A name that differs from an offered
/// tool's only in case is mapped to the offered one, the arguments are coerced against the tool's
/// schema, and the result is validated. A call naming no offered tool, or one that still fails its
/// schema, carries a refusal that tells the model what was wrong, so it can rewrite the call within the
/// same turn. A call of <see cref="ToolBridge.Name"/> is the call of the tool it names (<see cref="ToolBridge.Prepare"/>),
/// and a tool the bridge calls may also be called by its own name.
/// </summary>
internal static class ToolCallRepair
{
    private const int MaxProblemsShown = 8;

    public static PreparedCall Prepare(LlmToolCall call, IReadOnlyList<LlmToolDefinition> offered, ToolBridge? bridge = null)
    {
        var tool = Find(call.Name.Name, offered);
        if (bridge is not null && (tool is null || tool.Name == ToolBridge.Name))
        {
            if (tool is not null)
                return bridge.Prepare(call, offered);
            tool = bridge.Find(call.Name.Name);
        }

        if (tool is null)
            return new PreparedCall(call, null, UnknownTool(call.Name.Name, offered));

        return Repair(call, tool);
    }

    /// <summary><paramref name="call"/> named as <paramref name="tool"/>, its arguments coerced and validated against its schema.</summary>
    public static PreparedCall Repair(LlmToolCall call, LlmToolDefinition tool)
    {
        var schema = tool.ParametersSchema;
        var repaired = call with
        {
            Name = tool.Tool,
            Arguments = ToolSchemaValidator.Coerce(schema, call.Arguments),
        };

        var problems = ToolSchemaValidator.Validate(schema, repaired.Arguments);
        return problems.Count == 0
            ? new PreparedCall(repaired, tool, null)
            : new PreparedCall(repaired, tool, InvalidInput(tool.Name, problems));
    }

    // The exact name wins; otherwise a case-insensitive match counts only when it is the single one.
    public static LlmToolDefinition? Find(string name, IReadOnlyList<LlmToolDefinition> offered)
    {
        LlmToolDefinition? loose = null;
        var looseMatches = 0;
        foreach (var tool in offered)
        {
            if (string.Equals(tool.Name, name, StringComparison.Ordinal))
                return tool;
            if (string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                loose = tool;
                looseMatches++;
            }
        }

        return looseMatches == 1 ? loose : null;
    }

    private static string UnknownTool(string name, IReadOnlyList<LlmToolDefinition> offered) =>
        offered.Count == 0
            ? $"Error: there is no tool called '{name}'; no tools are offered right now."
            : $"Error: there is no tool called '{name}'. The tools offered are: "
              + $"{string.Join(", ", offered.Select(t => t.Name))}. Call one of those instead.";

    private static string InvalidInput(string name, IReadOnlyList<string> problems)
    {
        var shown = string.Join("; ", problems.Take(MaxProblemsShown));
        if (problems.Count > MaxProblemsShown)
            shown += $"; and {problems.Count - MaxProblemsShown} more";

        return $"Error: the '{name}' tool was not run because its input does not satisfy the tool's schema: "
               + $"{shown}. Rewrite the input to satisfy the schema and call the tool again.";
    }
}
