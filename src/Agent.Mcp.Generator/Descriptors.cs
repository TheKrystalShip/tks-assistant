using Microsoft.CodeAnalysis;

namespace TheKrystalShip.Agent.Mcp.Generator;

/// <summary>The build errors a tool or a skill can fail with.</summary>
internal static class Descriptors
{
    private const string Category = "TheKrystalShip.Agent.Mcp";

    public static readonly DiagnosticDescriptor MissingDescription = new DiagnosticDescriptor(
        "TKSMT001", "A tool has no description",
        "The tool '{0}' has no [Description]; the description is what the model reads to decide when to call it",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateName = new DiagnosticDescriptor(
        "TKSMT002", "Two tools share a name",
        "The tool name '{0}' is declared by {1} and by {2}",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NotPartial = new DiagnosticDescriptor(
        "TKSMT003", "A tool type is not partial",
        "The tool type {0} must be declared partial so the generator can add its constructor and settings",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor WrongBase = new DiagnosticDescriptor(
        "TKSMT004", "A tool type does not derive from AgentTool",
        "The tool type {0} must derive from AgentTool<TArgs>",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor BadName = new DiagnosticDescriptor(
        "TKSMT005", "A tool name is not valid",
        "The tool name '{0}' must be lowercase letters, digits and underscores, starting with a letter, at most 64 characters",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor HasConstructor = new DiagnosticDescriptor(
        "TKSMT006", "A tool type declares a constructor",
        "The tool type {0} declares a constructor; the generator writes it, so the server alone builds the tool with the product's JSON context",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnknownSkillTool = new DiagnosticDescriptor(
        "TKSMT007", "A skill names a tool nobody declares",
        "The skill '{0}' lists '{1}' in allowed-tools, which is not a tool declared in this project",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnknownTitleArgument = new DiagnosticDescriptor(
        "TKSMT008", "A tool's title names an argument the tool does not take",
        "The title of the tool {0} names '{1}', which is not an argument the model writes for it",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ReservedName = new DiagnosticDescriptor(
        "TKSMT009", "A tool takes a name the harness keeps for itself",
        "The tool {0} is named '{1}', which the harness reserves",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ReservedSkillName = new DiagnosticDescriptor(
        "TKSMT011", "A skill takes a name the harness keeps for its own",
        "The skill '{0}' takes a name the harness reserves for its own skill",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnreadableArguments = new DiagnosticDescriptor(
        "TKSMT010", "A tool's arguments are not a record the generator can read",
        "The arguments of the tool {0} ({1}) need a constructor or settable properties to read the names the model writes",
        Category, DiagnosticSeverity.Error, true);
}
