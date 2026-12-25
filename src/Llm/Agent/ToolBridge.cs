using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// The base tool <c>tool_call(name, arguments)</c>: it calls a tool the request does not declare, one of
/// <see cref="Tools"/>, as if the model had called it directly.
/// </summary>
/// <remarks>
/// <para>
/// <b>The call the host sees is the tool's own.</b> The loop unwraps a bridge call before anything else reads it: the
/// tool's events, its dispatch, the permission it asks, the loop guard and the recorded call all carry the tool's name
/// and its parsed arguments. Only what the model reads keeps the call as it was written, as a call of
/// <c>tool_call</c> with its result, so the conversation replays the bytes the model wrote
/// (<see cref="RecordedToolCall.Bridge"/>).
/// </para>
/// <para>
/// <b>arguments is a string.</b> An engine that constrains a call to its declared schema builds an object parameter's
/// shape from its declared properties, so a free-form object can only be <c>{}</c>; a string is not constrained. The
/// string holds the tool's arguments as a JSON object, or, for a tool with one parameter, that parameter's bare value.
/// The arguments are coerced and validated against the tool's schema as a direct call's are. The parameter is required: a
/// small model leaves an optional one out, and calls the tool with nothing.
/// </para>
/// <para>
/// <b>Mistakes a small model makes are answered, not run.</b> A bridge call nested in another's arguments is unwrapped
/// and runs. A tool's name written behind its skill's, <c>skill:tool</c>, is the tool's. A name that is no tool is answered by the host (<c>answer</c>: a skill's name gets that skill's tools), and
/// a call refused before it ran is reported to the host (<c>refused</c>), which counts a change it tried.
/// </para>
/// </remarks>
public sealed class ToolBridge
{
    /// <summary>The name the model calls the bridge by.</summary>
    public const string Name = "tool_call";

    /// <summary>How a tool listed for the bridge is called, as the text the model reads beside the list.</summary>
    public const string HowToCall =
        "Call one with tool_call: name is the tool's name alone, and arguments its parameters as a JSON object written in a "
        + "string, such as {\"query\": \"text\", \"limit\": 5}. A tool with one parameter takes its bare value instead.";

    // A call nested deeper than this is answered as unreadable.
    private const int MaxNesting = 4;

    /// <summary>What the model reads about the bridge.</summary>
    public static LlmToolDefinition Definition { get; } = new(
        new Tool(Name),
        "Calls a tool that is not in your tool list, one a skill or tool_search listed with its description and parameters.\n"
        + "- name is the tool's name.\n"
        + "- arguments is its parameters as a JSON object written in a string, such as {\"query\": \"text\"}; for a tool "
        + "with one parameter, its bare value, such as true.",
        [
            new LlmToolParameter("name", "The tool's name, as it was listed."),
            new LlmToolParameter(
                "arguments", "The tool's parameters as a JSON object in a string, or a one-parameter tool's bare value; {} for a tool without parameters."),
        ])
    {
        Title = "Call {name}",
    };

    private readonly Func<string, string?>? _answer;
    private readonly Action<string>? _refused;

    /// <param name="tools">The tools the bridge calls: the ones the request leaves out.</param>
    /// <param name="answer">
    /// Answers a name that is neither one of <paramref name="tools"/> nor a declared tool, such as a skill's name; null
    /// leaves the bridge's own answer, which lists the tools it calls.
    /// </param>
    /// <param name="refused">Told the name a bridge call gave when it is refused before the tool runs.</param>
    public ToolBridge(IReadOnlyList<LlmToolDefinition> tools, Func<string, string?>? answer = null, Action<string>? refused = null)
    {
        Tools = tools;
        _answer = answer;
        _refused = refused;
    }

    /// <summary>The tools the bridge calls.</summary>
    public IReadOnlyList<LlmToolDefinition> Tools { get; }

    /// <summary>
    /// One of <see cref="Tools"/> by name: the exact name, else the one name equal to it but for case, else the name behind the
    /// last <c>:</c>, <c>/</c> or <c>.</c> of one written with its skill's.
    /// </summary>
    public LlmToolDefinition? Find(string name) =>
        ToolCallRepair.Find(name, Tools)
        ?? (name.LastIndexOfAny([':', '/', '.']) is >= 0 and var at ? ToolCallRepair.Find(name[(at + 1)..], Tools) : null);

    /// <summary>
    /// The tool call <paramref name="call"/>, a call of the bridge, stands for: the tool's own call to run, with the bridge
    /// call kept as what the model sent; or a refusal the model reads.
    /// </summary>
    /// <param name="call">The call of the bridge, as the model wrote it.</param>
    /// <param name="declared">The tools the request declares, which the bridge also calls by name.</param>
    internal PreparedCall Prepare(LlmToolCall call, IReadOnlyList<LlmToolDefinition> declared)
    {
        var name = StringOf(call.Arguments, "name");
        var raw = PropertyOf(call.Arguments, "arguments");

        for (var depth = 0; ; depth++)
        {
            if (string.IsNullOrEmpty(name))
                return Refuse(call, name ?? "", "Error: tool_call needs name: the name of the tool to call, as it was listed.");

            var tool = string.Equals(name, Name, StringComparison.OrdinalIgnoreCase)
                ? null
                : Find(name) ?? ToolCallRepair.Find(name, declared);
            var parsed = ReadObject(raw, out var unreadable);

            // A bridge call written inside another one's arguments is the call meant, unless the tool takes such arguments.
            if (parsed is { } nested && depth < MaxNesting && StringOf(nested, "name") is { Length: > 0 } inner
                && PropertyOf(nested, "arguments") is { } innerArguments
                && (tool is null || !Declares(tool, "arguments")))
            {
                name = inner;
                raw = innerArguments;
                continue;
            }

            if (tool is null)
                return Refuse(call, name, _answer?.Invoke(name) ?? Unknown(name));

            var sent = call;
            var named = call with { Name = tool.Tool, Arguments = ToolArguments.Empty };
            if (unreadable is not null)
                return Refuse(named, sent, tool, name, Unreadable(tool.Name, unreadable));

            var arguments = parsed ?? BareValue(raw, tool, out unreadable);
            if (arguments is null)
                return Refuse(named, sent, tool, name, Unreadable(tool.Name, unreadable!));

            var prepared = ToolCallRepair.Repair(named with { Arguments = arguments.Value }, tool) with { Sent = sent };
            if (prepared.Refusal is not null)
                _refused?.Invoke(name);
            return prepared;
        }
    }

    private PreparedCall Refuse(LlmToolCall call, string name, string refusal)
    {
        _refused?.Invoke(name);
        return new PreparedCall(call, Definition, refusal);
    }

    private PreparedCall Refuse(LlmToolCall named, LlmToolCall sent, LlmToolDefinition tool, string name, string refusal)
    {
        _refused?.Invoke(name);
        return new PreparedCall(named, tool, refusal, sent);
    }

    private string Unknown(string name) =>
        Tools.Count == 0
            ? $"Error: there is no tool called '{name}' to call with tool_call."
            : $"Error: there is no tool called '{name}' to call with tool_call. The tools it calls are: "
              + $"{string.Join(", ", Tools.Select(t => t.Name))}.";

    private static string Unreadable(string tool, string problem) =>
        $"Error: the '{tool}' tool was not run because its arguments could not be read: {problem}. Write arguments as a "
        + "JSON object of the tool's parameters in a string, such as {\"query\": \"text\"}, and call tool_call again.";

    // The arguments as an object, when they are one or a string holding one; null otherwise. A string that starts as an
    // object and is not one is unreadable.
    private static JsonElement? ReadObject(JsonElement? raw, out string? unreadable)
    {
        unreadable = null;
        if (raw is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return ToolArguments.Empty;
        if (value.ValueKind == JsonValueKind.Object)
            return value;
        if (value.ValueKind != JsonValueKind.String)
            return null;

        var text = value.GetString()!.Trim();
        if (text.Length == 0)
            return ToolArguments.Empty;
        if (!text.StartsWith('{'))
            return null;

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.Clone();
            unreadable = "they are not a JSON object";
        }
        catch (JsonException ex)
        {
            unreadable = $"they are not valid JSON ({ex.Message.Split(" Path:", 2)[0].TrimEnd('.')})";
        }

        return null;
    }

    // A bare value given for a tool with one parameter, as that parameter; null with the problem otherwise.
    private static JsonElement? BareValue(JsonElement? raw, LlmToolDefinition tool, out string? unreadable)
    {
        unreadable = null;
        var parameters = tool.ParametersSchema.ValueKind == JsonValueKind.Object
                         && tool.ParametersSchema.TryGetProperty("properties", out var properties)
                         && properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().Select(p => p.Name).ToList()
            : [];
        if (parameters is not [var only])
        {
            unreadable = parameters.Count == 0
                ? "the tool takes no parameters, so arguments is empty"
                : $"a bare value is taken only by a tool with one parameter, and this one has {parameters.Count}: "
                  + string.Join(", ", parameters);
            return null;
        }

        var value = raw!.Value;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName(only);
            if (value.ValueKind == JsonValueKind.String)
                writer.WriteStringValue(Unquoted(value.GetString()!.Trim()));
            else
                value.WriteTo(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    // A bare value written as a JSON string literal is the text inside it.
    private static string Unquoted(string text)
    {
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
            return text;

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.GetString() ?? text;
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static bool Declares(LlmToolDefinition tool, string parameter) =>
        tool.ParametersSchema.ValueKind == JsonValueKind.Object
        && tool.ParametersSchema.TryGetProperty("properties", out var properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(parameter, out _);

    private static JsonElement? PropertyOf(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) ? value : null;

    private static string? StringOf(JsonElement arguments, string name) =>
        PropertyOf(arguments, name) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() : null;
}
