using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Schedules;

/// <summary>
/// OpenCode's schedule tools, run by the harness for the conversation a turn is in: <c>schedule_create</c>,
/// <c>schedule_list</c> and <c>schedule_remove</c>, which act on that conversation's own schedules alone.
/// </summary>
public static class ScheduleTools
{
    public const string Create = "schedule_create";
    public const string List = "schedule_list";
    public const string Remove = "schedule_remove";

    /// <summary>Whether the harness runs <paramref name="tool"/> as a schedule tool.</summary>
    public static bool Handles(Tool tool) => tool.Name is Create or List or Remove;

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
        "Fails, and says why, when this conversation's tools are on the person's device or the time is not a form below.\n"
        + "Wakes this conversation later with prompt, unattended: what your tools ask then reaches the person as a notification.\n"
        + "- One of: in ('30m', '2h': once), at ('08:00' or '2026-12-02T08:00', local: once), every ('15m' or more; "
        + "at sets its first time) or cron (5 fields, local, 5 minutes apart or more).\n"
        + "- if wakes only when its check matches; until ends it, unwoken, once its check matches. One at most.",
        """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "A short name the person reads: 'Morning check'." },
            "prompt": { "type": "string", "description": "What the wake tells you to do, as the person would ask it." },
            "in": { "type": "string", "description": "Once, after this delay: '30m', '2h', '1d'." },
            "at": { "type": "string", "description": "Once at this local time, or with every the first time." },
            "every": { "type": "string", "description": "Repeat at this interval: '15m', '1h', '1d'." },
            "cron": { "type": "string", "description": "Five-field cron in the person's local time: '0 8 * * *'." },
            "if": CHECK,
            "until": CHECK
          },
          "required": ["title", "prompt"]
        }
        """.Replace("CHECK", CheckSchema, StringComparison.Ordinal))
        with { Title = "Schedule \"{title}\"", Kind = ToolClasses.Write };

    public static LlmToolDefinition ListDefinition { get; } = LlmToolDefinition.FromSchema(
        new Tool(List),
        "Fails never. Lists this conversation's schedules: id, title, when, the next time, and what came of the last one.",
        """{ "type": "object", "properties": {} }""")
        with { Title = "List the schedules", Kind = ToolClasses.Read };

    public static LlmToolDefinition RemoveDefinition { get; } = LlmToolDefinition.FromSchema(
        new Tool(Remove),
        "Fails when this conversation holds no schedule of this id.\nRemoves one of this conversation's schedules.",
        """
        {
          "type": "object",
          "properties": { "id": { "type": "string", "description": "The schedule's id, from schedule_create or schedule_list." } },
          "required": ["id"]
        }
        """)
        with { Title = "Remove a schedule", Kind = ToolClasses.Write };
}

/// <summary>The arguments of <c>schedule_create</c>, as the model writes them.</summary>
internal sealed record ScheduleCreateArgs
{
    public string? Title { get; init; }
    public string? Prompt { get; init; }
    public string? In { get; init; }
    public string? At { get; init; }
    public string? Every { get; init; }
    public string? Cron { get; init; }
    public ScheduleCheckArgs? If { get; init; }
    public ScheduleCheckArgs? Until { get; init; }
}

/// <summary>A check of <c>schedule_create</c>, as the model writes it.</summary>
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
