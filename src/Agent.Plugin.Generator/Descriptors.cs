using Microsoft.CodeAnalysis;

namespace TheKrystalShip.Agent.Plugin.Generator;

/// <summary>The build errors a tool or a skill can fail with.</summary>
internal static class Descriptors
{
    private const string Category = "TheKrystalShip.Agent.Plugin";

    public static readonly DiagnosticDescriptor MissingDescription = new DiagnosticDescriptor(
        "TKSAT001", "A tool has no description",
        "The tool '{0}' has no [Description]; the description is what the model reads to decide when to call it",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateName = new DiagnosticDescriptor(
        "TKSAT002", "Two tools share a name",
        "The tool name '{0}' is declared by {1} and by {2}",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NotPartial = new DiagnosticDescriptor(
        "TKSAT003", "A tool type is not partial",
        "The tool type {0} must be declared partial so the generator can add its schema and reader",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor WrongBase = new DiagnosticDescriptor(
        "TKSAT004", "A tool type does not derive from AssistantTool",
        "The tool type {0} must derive from AssistantTool<TArgs, TPrincipal>",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor BadName = new DiagnosticDescriptor(
        "TKSAT005", "A tool name is not valid",
        "The tool name '{0}' must be lowercase letters, digits and underscores, starting with a letter, at most 64 characters",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedArgument = new DiagnosticDescriptor(
        "TKSAT006", "A tool argument cannot be read from the model's JSON",
        "The argument '{0}' of the tool {1}: {2}",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnknownSkillTool = new DiagnosticDescriptor(
        "TKSAT007", "A skill names a tool nobody declares",
        "The skill '{0}' lists '{1}' in allowed-tools, which is not a tool declared in this project",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateArgument = new DiagnosticDescriptor(
        "TKSAT008", "Two arguments of a tool share a name",
        "The tool {0} has two arguments the model writes as '{1}'",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnknownTitleArgument = new DiagnosticDescriptor(
        "TKSAT009", "A tool's title names an argument the tool does not take",
        "The title of the tool {0} names '{1}', which is not an argument the model writes for it",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ReservedName = new DiagnosticDescriptor(
        "TKSAT010", "A tool takes a name the harness keeps for itself",
        "The tool {0} is named '{1}', which the harness reserves; the harness would refuse the profile",
        Category, DiagnosticSeverity.Error, true);
}
