using System.Collections.Generic;

using Microsoft.CodeAnalysis;

namespace TheKrystalShip.Agent.Mcp.Generator;

/// <summary>One tool, read from its declaration.</summary>
internal sealed class ToolInfo
{
    public string Name = "";
    public string? Description;
    public int Class;
    public int Loading;
    public string? Title;
    public int Order;
    public int ResultLimit;
    public int TimeoutSeconds;
    public bool Parallel = true;
    public bool Replay = true;
    public bool Repeatable;
    public bool FailureTolerant;
    public bool Hidden;
    public int Permission;
    public string? RuleTitle;

    public string TypeDisplay = "";
    public string Namespace = "";
    public List<string> Containers = new List<string>();
    public string TypeName = "";
    public string FilePath = "";
    public int Position;
    public Location Location = Location.None;
    public Location NameLocation = Location.None;
    public bool IsPartial;
    public bool DerivesFromBase;
    public bool DeclaresConstructor;

    /// <summary>What the model writes for each argument, as the product's JSON context names it.</summary>
    public List<string> ArgumentNames = new List<string>();

    public bool ArgumentsReadable = true;
    public string ArgumentsName = "";
    public List<Diagnostic> Problems = new List<Diagnostic>();
}

/// <summary>A skill's frontmatter, as far as the build checks it.</summary>
internal sealed class SkillInfo
{
    public string Path = "";
    public string Name = "";
    public Location Location = Location.None;
    public List<KeyValuePair<string, Location>> AllowedTools = new List<KeyValuePair<string, Location>>();
}
