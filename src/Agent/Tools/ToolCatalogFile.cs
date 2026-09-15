using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tools;

/// <summary>One tool as the catalog file describes it.</summary>
/// <param name="Name">What the model is offered and calls it by.</param>
/// <param name="Capability">
/// The stable identifier of what it does, for a host that binds its handlers to that rather than to
/// the name. Null when the entry declares none.
/// </param>
/// <param name="Label">A short human label a surface shows while the tool runs, or null.</param>
/// <param name="Definition">What the model is given: the description and every parameter.</param>
public sealed record ToolEntry(string Name, string? Capability, string? Label, LlmToolDefinition Definition);

/// <summary>
/// <c>tools.json</c>: everything the model reads about a tool, kept on disk so routing is tuned by
/// editing a file rather than by a rebuild.
/// </summary>
/// <remarks>
/// <para>
/// The file is an object keyed by tool name. Each entry carries a <c>description</c>, an optional
/// <c>label</c> and <c>capability</c>, and <c>params</c>: a list of <c>name</c>, <c>description</c>,
/// <c>type</c> (<c>string</c> unless given), <c>required</c> (true unless given) and an optional
/// <c>enum</c>.
/// </para>
/// <para>
/// <b>Read once, when the host starts.</b> The catalog is the contract between the model and the code
/// that runs its calls, and swapping it under a turn in flight would let a tool be offered and then
/// not exist when it is called. An edit takes a restart, and the restart is what validates it.
/// </para>
/// <para>
/// <b>The file describes; it does not decide.</b> Who is offered a tool and whether a call runs at
/// once or waits for a person are the host's to declare in code. A text file that could move a
/// proposal into the tools that act immediately would be an escalation nobody reviewed.
/// </para>
/// </remarks>
public static class ToolCatalogFile
{
    public const string FileName = "tools.json";

    private static readonly IReadOnlySet<string> KnownTypes =
        new HashSet<string>(StringComparer.Ordinal) { "string", "integer", "number", "boolean" };

    /// <summary>Reads and validates <see cref="FileName"/> in <paramref name="directory"/>.</summary>
    public static IReadOnlyList<ToolEntry> Read(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new AssistantTextUnavailableException(
                "No prompt directory is configured. The assistant's prompts and tool definitions live on "
                + "disk; point it at the directory they were installed into.");

        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            throw new AssistantTextUnavailableException(
                $"{path} does not exist. The assistant's tool definitions live on disk; reinstall them "
                + "from the deploy.");

        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>
    /// Validates catalog text. <paramref name="source"/> names it in every message, so a refusal says
    /// which file to fix.
    /// </summary>
    public static IReadOnlyList<ToolEntry> Parse(string json, string source)
    {
        Dictionary<string, ToolDocument>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(json, ToolCatalogJsonContext.Default.DictionaryStringToolDocument);
        }
        catch (JsonException ex)
        {
            throw new AssistantTextUnavailableException($"{source} is not valid JSON: {ex.Message}");
        }

        if (parsed is null || parsed.Count == 0)
            throw new AssistantTextUnavailableException($"{source} describes no tools.");

        return parsed.Select(kv => Entry(kv.Key, kv.Value, source)).ToArray();
    }

    /// <summary>
    /// Refuses a catalog whose tools and a host's implementation disagree, naming both directions at
    /// once. Each way it can fail loses something different: a thing the code implements with no entry
    /// is a tool the model silently never uses, and an entry nothing implements is a tool offered to the
    /// model that fails the turn it is called on.
    /// </summary>
    /// <param name="source">The file, for the message.</param>
    /// <param name="described">What the file declares — tool names, or capability ids.</param>
    /// <param name="implemented">What the code can run, keyed the same way.</param>
    /// <param name="kind">What the keys are, for the message: <c>tool</c>, <c>capability</c>.</param>
    public static void RequireAgreement(
        string source, IEnumerable<string> described, IEnumerable<string> implemented, string kind)
    {
        var declared = described.ToHashSet(StringComparer.Ordinal);
        var handled = implemented.ToHashSet(StringComparer.Ordinal);

        var missing = handled.Except(declared).Order(StringComparer.Ordinal).ToList();
        var unknown = declared.Except(handled).Order(StringComparer.Ordinal).ToList();
        if (missing.Count == 0 && unknown.Count == 0)
            return;

        var problems = new List<string>();
        if (missing.Count > 0)
            problems.Add(
                $"it describes no tool for {missing.Count} {kind}(s) the assistant implements: "
                + $"{string.Join(", ", missing)}. Each needs an entry; restore them or reinstall the file "
                + "from the deploy");
        if (unknown.Count > 0)
            problems.Add(
                $"it describes {unknown.Count} {kind}(s) the assistant has no handler for: "
                + $"{string.Join(", ", unknown)}. A tool the model is offered but nothing can run fails the "
                + "turn it is called on; remove them or correct the entry");

        throw new AssistantTextUnavailableException($"{source} disagrees with the code: {string.Join("; and ", problems)}.");
    }

    private static ToolEntry Entry(string name, ToolDocument doc, string source)
    {
        if (string.IsNullOrWhiteSpace(doc.Description))
            throw new AssistantTextUnavailableException(
                $"{source}: tool '{name}' has no description. The description is how the model knows when "
                + "to call it; an empty one silently removes the tool from play.");

        var parameters = (doc.Params ?? []).Select(p => Parameter(name, p, source)).ToArray();

        return new ToolEntry(
            name,
            string.IsNullOrWhiteSpace(doc.Capability) ? null : doc.Capability.Trim(),
            string.IsNullOrWhiteSpace(doc.Label) ? null : doc.Label.Trim(),
            new LlmToolDefinition(new Tool(name), doc.Description.Trim(), parameters));
    }

    private static LlmToolParameter Parameter(string tool, ParameterDocument doc, string source)
    {
        if (string.IsNullOrWhiteSpace(doc.Name))
            throw new AssistantTextUnavailableException($"{source}: a parameter of '{tool}' has no name.");

        if (string.IsNullOrWhiteSpace(doc.Description))
            throw new AssistantTextUnavailableException(
                $"{source}: parameter '{doc.Name}' of '{tool}' has no description. The description is what "
                + "the model routes on; an empty one is not a valid tuning.");

        if (!KnownTypes.Contains(doc.Type))
            throw new AssistantTextUnavailableException(
                $"{source}: parameter '{doc.Name}' of '{tool}' has type '{doc.Type}', which is not one of "
                + $"{string.Join(", ", KnownTypes.Order(StringComparer.Ordinal))}.");

        return new LlmToolParameter(
            doc.Name, doc.Description.Trim(), doc.Required, doc.Type, doc.Enum is { Count: > 0 } values ? values : null);
    }
}

/// <remarks>
/// Settable rather than init-only: the source generator assigns every init-only property it knows,
/// so a default written on one is replaced by null or false when the file leaves the key out.
/// </remarks>
internal sealed class ToolDocument
{
    public string? Capability { get; set; }

    public string? Label { get; set; }

    public string? Description { get; set; }

    public List<ParameterDocument>? Params { get; set; }
}

/// <inheritdoc cref="ToolDocument"/>
internal sealed class ParameterDocument
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public bool Required { get; set; } = true;

    public string Type { get; set; } = "string";

    [JsonPropertyName("enum")]
    public List<string>? Enum { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(Dictionary<string, ToolDocument>))]
internal sealed partial class ToolCatalogJsonContext : JsonSerializerContext;
