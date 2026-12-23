using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// A tool whose arguments are values and not a type: for a server whose tools are known only when it starts, because they are
/// made from a catalogue it loads. A tool known when the server is built is an <see cref="AgentTool{TArgs}"/>, which the build
/// checks.
/// </summary>
/// <remarks>
/// It is held to what the build holds a declared tool to, as it is made: a server with one that has no name, no words, a name
/// the harness keeps or an argument nobody described does not start. A name two tools share is refused where the tools are
/// put together, whichever way each was made.
/// </remarks>
public abstract partial class DescribedTool : AgentTool
{
    private readonly IReadOnlyList<ToolArgument> _arguments;

    /// <param name="json">The JSON the server calls the tool with, as <see cref="IAgentToolRegistry.AddTool"/> hands it over.</param>
    /// <param name="declaration">The tool's name, words and class, and how the harness runs it.</param>
    /// <param name="arguments">The arguments, in the order the model reads them.</param>
    /// <exception cref="InvalidOperationException">The declaration or an argument is not one a tool may have.</exception>
    protected DescribedTool(AgentJson json, AgentToolDeclaration declaration, IReadOnlyList<ToolArgument> arguments)
        : base(json, Held(declaration, arguments), SchemaOf(arguments))
    {
        _arguments = [.. arguments];
    }

    /// <summary>Runs one call as the caller in <paramref name="context"/>.</summary>
    protected abstract ValueTask<ToolOutcome> RunAsync(SentArguments args, ToolContext context);

    private protected sealed override ValueTask<ToolOutcome> RunAsync(JsonElement arguments, ToolContext context) =>
        RunAsync(SentArguments.Read(_arguments, arguments), context);

    private static AgentToolDeclaration Held(AgentToolDeclaration declaration, IReadOnlyList<ToolArgument> arguments)
    {
        void Must(bool holds, string what)
        {
            if (!holds)
                throw new InvalidOperationException($"The tool '{declaration.Name}' {what}.");
        }

        Must(ToolName().IsMatch(declaration.Name), "must be named in lowercase letters, digits and underscores, starting with a letter, at most 64 characters");
        Must(!ReservedToolNames.Contains(declaration.Name), "has a name the harness reserves");
        Must(!string.IsNullOrWhiteSpace(declaration.Description), "has no description, which is what the model reads to decide when to call it");
        foreach (var argument in arguments)
        {
            Must(ArgumentName().IsMatch(argument.Name), $"names an argument '{argument.Name}', which is not letters, digits and underscores starting with a small letter");
            Must(!string.IsNullOrWhiteSpace(argument.Description), $"has an argument '{argument.Name}' with no description");
            Must(Enum.IsDefined(argument.Kind), $"has an argument '{argument.Name}' of no kind there is");
            Must(argument.Choices.Count == 0 || argument.Kind is ToolArgumentKind.Text or ToolArgumentKind.Texts, $"has an argument '{argument.Name}' with choices that is no text");
            Must(argument.Choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() == argument.Choices.Count, $"has an argument '{argument.Name}' with a choice twice");
        }

        Must(arguments.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == arguments.Count, "has two arguments of one name");
        foreach (var filled in TitleArgument().Matches(declaration.Title ?? "").Select(m => m.Groups[1].Value.Trim()))
            Must(arguments.Any(a => a.Name == filled), $"has a title that names '{filled}', which is not an argument of it");
        return declaration;
    }

    private static JsonElement SchemaOf(IReadOnlyList<ToolArgument> arguments) => JsonSerializer.SerializeToElement(
        new ArgumentsSchema
        {
            // In the order described: the model reads them so.
            Properties = new Dictionary<string, ArgumentSchema>(arguments.Select(a => KeyValuePair.Create(a.Name, Schema(a))), StringComparer.Ordinal),
            Required = arguments.Any(a => a.Required) ? [.. arguments.Where(a => a.Required).Select(a => a.Name)] : null,
        },
        ArgumentsSchemaJson.Default.ArgumentsSchema);

    private static ArgumentSchema Schema(ToolArgument argument)
    {
        IReadOnlyList<string>? choices = argument.Choices.Count > 0 ? argument.Choices : null;
        return argument.Kind switch
        {
            ToolArgumentKind.Text => new ArgumentSchema { Type = "string", Description = argument.Description, Enum = choices },
            ToolArgumentKind.Number => new ArgumentSchema { Type = "number", Description = argument.Description },
            ToolArgumentKind.YesNo => new ArgumentSchema { Type = "boolean", Description = argument.Description },
            ToolArgumentKind.Texts => new ArgumentSchema { Type = "array", Description = argument.Description, Items = new ArgumentSchema { Type = "string", Enum = choices } },
            _ => throw new InvalidOperationException($"There is no schema of {argument.Kind}."),
        };
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex ToolName();

    [GeneratedRegex("^[a-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex TitleArgument();
}

/// <summary>The JSON Schema of a described tool's arguments.</summary>
internal sealed record ArgumentsSchema
{
    public string Type { get; init; } = "object";

    public required Dictionary<string, ArgumentSchema> Properties { get; init; }

    public IReadOnlyList<string>? Required { get; init; }
}

/// <summary>The JSON Schema of one argument.</summary>
internal sealed record ArgumentSchema
{
    public string? Description { get; init; }

    public required string Type { get; init; }

    public IReadOnlyList<string>? Enum { get; init; }

    public ArgumentSchema? Items { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArgumentsSchema))]
internal sealed partial class ArgumentsSchemaJson : JsonSerializerContext;
