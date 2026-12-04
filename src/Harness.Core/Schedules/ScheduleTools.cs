using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Schedules;

/// <summary>
/// The cron tools, run by the harness for the conversation a turn is in: <c>cron_create</c>, <c>cron_list</c> and
/// <c>cron_delete</c>, which act on that conversation's own schedules alone.
/// </summary>
public static class ScheduleTools
{
    public const string Create = "cron_create";
    public const string List = "cron_list";
    public const string Delete = "cron_delete";

    /// <summary>Whether the harness runs <paramref name="tool"/> as a cron tool.</summary>
    public static bool Handles(Tool tool) => tool.Name is Create or List or Delete;

    private const string CheckSchema =
        """
        {
          "type": "object",
          "description": "A check run without you before each wake: one of your read tools, called with these arguments, and a pattern matched against its result.",
          "properties": {
            "tool": { "type": "string", "description": "A read tool of yours." },
            "arguments": { "type": "object", "description": "Its arguments." },
            "matches": { "type": "string", "description": "A case-insensitive regular expression matched against the tool's result text." },
            "says": { "type": "string", "description": "What a match means, in the person's words: 'The export is ready'." }
          },
          "required": ["tool", "matches", "says"]
        }
        """;

    public static LlmToolDefinition CreateDefinition { get; } = LlmToolDefinition.FromSchema(
        new Tool(Create),
        "Wakes this conversation later with prompt, unattended: what your tools ask then reaches the person as a notification.\n"
        + "- when, in the person's local time: 'in 30m' or 'at 2026-12-05 09:00' once; 'every 15m' (5 minutes or more; "
        + "'every 1d at 08:00' sets its first time); or a five-field cron, '0 8 * * *'.\n"
        + "- if wakes only when its check matches; until ends it, unwoken, once its check matches. One at most.",
        """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "A short name the person reads: 'Morning check'." },
            "prompt": { "type": "string", "description": "What the wake tells you to do, as the person would ask it." },
            "when": { "type": "string", "description": "When it fires, in one of the forms above." },
            "if": CHECK,
            "until": CHECK
          },
          "required": ["title", "prompt", "when"]
        }
        """.Replace("CHECK", CheckSchema, StringComparison.Ordinal))
        with { Title = "Schedule \"{title}\"", Kind = ToolClasses.Write };

    public static LlmToolDefinition ListDefinition { get; } = LlmToolDefinition.FromSchema(
        new Tool(List),
        "Lists this conversation's schedules: id, title, when, the next time, and what came of the last one.",
        """{ "type": "object", "properties": {} }""")
        with { Title = "List the schedules", Kind = ToolClasses.Read };

    public static LlmToolDefinition DeleteDefinition { get; } = LlmToolDefinition.FromSchema(
        new Tool(Delete),
        "Deletes one of this conversation's schedules.",
        """
        {
          "type": "object",
          "properties": { "id": { "type": "string", "description": "The schedule's id, from cron_create or cron_list." } },
          "required": ["id"]
        }
        """)
        with { Title = "Delete a schedule", Kind = ToolClasses.Write };
}

/// <summary>The arguments of <c>cron_create</c>, as the model writes them.</summary>
internal sealed record ScheduleCreateArgs
{
    public string? Title { get; init; }
    public string? Prompt { get; init; }
    public string? When { get; init; }
    public ScheduleCheckArgs? If { get; init; }
    public ScheduleCheckArgs? Until { get; init; }
}

/// <summary>A check of <c>cron_create</c>, as the model writes it.</summary>
internal sealed record ScheduleCheckArgs
{
    public string? Tool { get; init; }
    public JsonElement? Arguments { get; init; }
    public string? Matches { get; init; }
    public string? Says { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ScheduleCreateArgs))]
[JsonSerializable(typeof(ScheduleInfo))]
[JsonSerializable(typeof(ScheduleList))]
internal sealed partial class ScheduleJson : JsonSerializerContext;
