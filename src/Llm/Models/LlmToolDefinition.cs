using System.Text.Json;

using TheKrystalShip.Llm.Backends;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A single parameter of a tool in the flat form: a name, a type and a description. It is a
/// convenience for building a parameter schema (<see cref="ToolSchema.BuildParameters"/>), and the
/// view <see cref="LlmToolDefinition.Parameters"/> reads back from one.
/// </summary>
/// <param name="Name">The argument's name.</param>
/// <param name="Description">What the argument is, as the model reads it.</param>
/// <param name="Required">Whether the model must supply it.</param>
/// <param name="Type">The JSON Schema type of the value.</param>
/// <param name="AllowedValues">
/// Optional closed set of permitted values. When non-empty, the schema carries it as the JSON-schema
/// <c>enum</c> constraint so the model is steered to a valid value — the reliability lever for small
/// local models on a categorical parameter (e.g. a command verb). Null/empty leaves the value
/// unconstrained.
/// </param>
public record LlmToolParameter(
    string Name,
    string Description,
    bool Required = true,
    string Type = "string",
    IReadOnlyList<string>? AllowedValues = null);

/// <summary>
/// Declarative definition of a tool the model may call. The set of definitions passed to the client
/// IS the whitelist of callable tools.
/// <para>
/// The parameters are a JSON Schema object (<see cref="ParametersSchema"/>) that both backends send
/// verbatim, so a tool can declare nested objects, arrays and any constraint the model's chat
/// template understands. A flat list of <see cref="LlmToolParameter"/> builds such a schema.
/// </para>
/// </summary>
/// <param name="Tool">The tool's identifier.</param>
/// <param name="Description">What the tool does, as the model reads it.</param>
/// <param name="ParametersSchema">The JSON Schema of the tool's arguments; an object schema.</param>
public sealed record LlmToolDefinition(Tool Tool, string Description, JsonElement ParametersSchema)
{
    /// <summary>A tool whose parameters are the flat list <paramref name="parameters"/>.</summary>
    public LlmToolDefinition(Tool tool, string description, IReadOnlyList<LlmToolParameter> parameters)
        : this(tool, description, ToolSchema.BuildParameters(parameters))
    {
    }

    /// <summary>The tool's name, provided for wire-format serialization convenience.</summary>
    public string Name => Tool.Name;

    /// <summary>
    /// The most characters of this tool's result the model is shown, cut at a line break with a footer
    /// saying how much was left out. When null, <see cref="Agent.LlmAgentOptions.MaxToolOutputChars"/>
    /// applies. A tool that pages its own output declares the page it returns here.
    /// </summary>
    public int? ResultLimit { get; init; }

    /// <summary>
    /// How a surface titles one call of the tool, as a pattern filled from the call's arguments
    /// (<see cref="ToolTitle"/>): <c>Console of {server}[, run {run}]</c>. Never shown to the model. Null
    /// leaves a surface to name the call by the tool.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// The tool's class as a surface counts its calls (read, search, write and so on), carried on the
    /// tool's events and its recorded calls. Never shown to the model; null when the definer gave none.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>Whether the tool is a poller: an unchanged answer to the same call is not a loop.</summary>
    public bool Repeatable { get; init; }

    /// <summary>
    /// Whether one tool stands for every action, a shell: that a call succeeded says nothing of progress, so the loop guard
    /// counts its calls in a row that brought nothing the turn had not seen.
    /// </summary>
    public bool General { get; init; }

    /// <summary>Whether a failure of the tool is a finding, never a reason to stop the turn.</summary>
    public bool FailureTolerant { get; init; }

    /// <summary>
    /// The schema's top-level properties as a flat list, for a surface that lists a tool's parameters.
    /// A parameter whose schema has no <c>type</c> reads as a string.
    /// </summary>
    public IReadOnlyList<LlmToolParameter> Parameters => ToolSchema.ReadParameters(ParametersSchema);

    public static LlmToolDefinition Create(
        Tool tool, string description, params LlmToolParameter[] parameters) =>
        new(tool, description, parameters);

    /// <summary>
    /// A tool whose parameters are the JSON Schema in <paramref name="parametersSchema"/>. The text
    /// must be a JSON object.
    /// </summary>
    public static LlmToolDefinition FromSchema(Tool tool, string description, string parametersSchema) =>
        new(tool, description, ToolSchema.ParseSchema(parametersSchema));
}
