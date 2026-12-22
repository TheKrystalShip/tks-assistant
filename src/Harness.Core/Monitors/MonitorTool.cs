using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// The harness's <c>monitor</c> tool: one tool for everything that brings the assistant back to a conversation after its
/// turn has ended, a time, a read tool's result or an event of the product, and for stopping what it watches.
/// </summary>
public static class MonitorTool
{
    public const string Name = "monitor";

    /// <summary>The permission a monitor is made under; its pattern is the source, one of <see cref="MonitorSources"/>.</summary>
    public const string Permission = Name;

    /// <summary>Whether the harness runs <paramref name="tool"/> as <c>monitor</c>.</summary>
    public static bool Handles(Tool tool) => tool.Name == Name;

    /// <summary>The definition the model reads, for an agent that offers <paramref name="events"/> (none for most).</summary>
    public static LlmToolDefinition For(IReadOnlyList<ProfileEvent>? events)
    {
        var hasEvents = events is { Count: > 0 };
        var described = new StringBuilder();
        if (hasEvents)
        {
            described.Append("Event types:\n");
            foreach (var e in events!)
            {
                described.Append("- ").Append(e.Name).Append(": ").Append(e.Description.Trim());
                if (EventArguments(e) is { Length: > 0 } arguments)
                    described.Append(" Arguments: ").Append(arguments).Append('.');
                described.Append('\n');
            }
        }

        var description =
            "Watches something in the background and wakes you in this conversation when it happens, so you can tell the "
            + "person or act. Once your reply is sent you stop running: nothing brings you back to check, wait or follow up "
            + "except a monitor. Use it whenever you would tell the person you will let them know, keep an eye on something, "
            + "check again later or remind them, and whenever they ask for something each time, or once something else has happened.\n"
            + "watch is one of:\n"
            + "- a call of one of your read tools, written as you would make it: tool_name(argument='value'), or tool_name() for "
            + "one that takes no arguments. "
            + "It is made for you every few seconds at first, then less often. With until, a case-insensitive regular "
            + "expression, you are woken once the result text matches it; without until, once the result changes.\n"
            + (hasEvents ? "- an event type with its arguments, written the same way: event_name(argument='value'). until, when given, filters what it reports.\n" : "")
            + "- a time: 'in 30m', 'at 18:00', 'at 2026-12-05 09:00' (once); 'every 2h', 'every 1d at 08:00' or a cron "
            + "'0 8 * * 1-5' (again).\n"
            + "Choose the call whose result will read differently once it happens, narrowed with its arguments to the one "
            + "thing you wait for, and write until for the text it will show then. The call is made once right away; when "
            + "until already matches, nothing is made.\n"
            + "A monitor of a call" + (hasEvents ? " or an event" : "") + " ends after its first wake, or after 'for' ("
            + (hasEvents ? "1d for a call, 7d for an event, unless given" : "1d unless given") + "); when that runs out first you "
            + "are woken once to say so. repeat true keeps watching after a wake" + (hasEvents ? ", an event until it is stopped" : "") + ".\n"
            + "When woken, you read what was reported and your prompt. The person's monitors are listed in the "
            + "reminder; stop with one's id ends it.\n"
            + described;

        return LlmToolDefinition.FromSchema(new Tool(Name), description.TrimEnd('\n'), Schema)
            with { Title = "Monitor \"{description}\"", Kind = ToolClasses.Write, ResultLimit = MonitorRecord.ResultChars };
    }

    private const string Schema =
        """
        { "type": "object", "properties": {
            "watch": { "type": "string", "description": "A read tool's call with its arguments, an event, or a time: see above." },
            "until": { "type": "string", "description": "For a call or an event: a case-insensitive regular expression for the text you wait for. Leave it out to be woken on any change." },
            "description": { "type": "string", "description": "What you are waiting for, as the person reads it: 'valheim is ready to join'." },
            "prompt": { "type": "string", "description": "What to do when woken, as the person would ask it: 'Tell me valheim is ready and how to join.', 'Remind me to restart it.'" },
            "for": { "type": "string", "description": "How long to watch: '15m', '2h', '3d'." },
            "repeat": { "type": "boolean", "default": false, "description": "true when the person wants it each time or every time: you are woken again and again. false when once is enough: the monitor ends after the first." },
            "stop": { "type": "string", "description": "Only to end a monitor: its id from the reminder, m_ and ten characters." }
        }, "required": ["watch", "description", "repeat"] }
        """;

    // The arguments an event type takes, one by name and type: enough for the model to fill them in.
    private static string EventArguments(ProfileEvent e)
    {
        if (e.InputSchema.ValueKind != JsonValueKind.Object
            || !e.InputSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return "";

        var listed = new List<string>();
        foreach (var property in properties.EnumerateObject())
        {
            var type = property.Value.TryGetProperty("type", out var t)
                ? t.ValueKind == JsonValueKind.Array
                    ? string.Join('|', t.EnumerateArray().Select(x => x.GetString()).Where(x => x is not "null"))
                    : t.GetString()
                : "any";
            var note = property.Value.TryGetProperty("description", out var d) && d.GetString() is { Length: > 0 } text ? $" ({text.Trim()})" : "";
            listed.Add($"{property.Name} ({type}){note}");
        }

        return string.Join(", ", listed);
    }
}

/// <summary>The arguments of <c>monitor</c>, as the model writes them.</summary>
internal sealed record MonitorArgs
{
    public string? Description { get; init; }
    public string? Prompt { get; init; }

    /// <summary>What to watch: a read tool's call, an event's, or a time.</summary>
    public string? Watch { get; init; }

    /// <summary>The pattern a result must match; absent, any change wakes.</summary>
    public string? Until { get; init; }

    // The same, as a model may still write them apart.
    public string? Tool { get; init; }
    public JsonElement? Arguments { get; init; }
    public string? Event { get; init; }
    public string? Matches { get; init; }
    public string? On { get; init; }
    public string? At { get; init; }
    public string? For { get; init; }

    /// <summary>Whether it wakes again after its first: a boolean, or the words a model writes for one, "true", "false".</summary>
    public JsonElement? Repeat { get; init; }

    /// <summary>The same the other way round, as a model may still write it.</summary>
    public JsonElement? Once { get; init; }

    /// <summary>A monitor's id; a model that reads it as a switch writes a boolean or "true", which names no monitor.</summary>
    public JsonElement? Stop { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MonitorArgs))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class MonitorJson : JsonSerializerContext;
