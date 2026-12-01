using System.Collections.Generic;

using Microsoft.CodeAnalysis;

namespace TheKrystalShip.Agent.Plugin.Generator;

internal enum ArgKind
{
    Text,
    Whole,
    Real,
    Flag,
    Choice,

    /// <summary>An object of text values, keyed by text.</summary>
    Map,
}

/// <summary>One argument of a tool, read from its argument record.</summary>
internal sealed class ArgInfo
{
    /// <summary>The constructor parameter or property the value goes to.</summary>
    public string Member = "";

    /// <summary>What the model writes.</summary>
    public string Wire = "";

    public string? Description;
    public bool Required;
    public ArgKind Kind;
    public bool IsList;
    public bool IsArray;
    public bool Verbatim;

    /// <summary>The member's type as written in generated code, nullability included.</summary>
    public string TypeDisplay = "";

    /// <summary>The scalar (or element) type the value converts to, for a cast.</summary>
    public string TargetDisplay = "";

    public long Min = long.MinValue;
    public long Max = long.MaxValue;

    /// <summary>The smallest and largest value the member's own type holds; a bound equal to one of these is not written to the schema.</summary>
    public long TypeMin = long.MinValue;
    public long TypeMax = long.MaxValue;
    public double RealMin = double.MinValue;
    public double RealMax = double.MaxValue;
    public bool HasRange;

    public List<string> EnumWire = new List<string>();
    public List<string> EnumValues = new List<string>();

    /// <summary>A C# expression for the value when the model gave none; null when the member has no default.</summary>
    public string? DefaultExpression;
}

/// <summary>One tool, read from its declaration.</summary>
internal sealed class ToolInfo
{
    public string Name = "";
    public string? Description;
    public string ClassName = "";
    public string? Title;
    public int Loading;
    public int Order;
    public int ResultLimit;
    public int TimeoutSeconds;
    public bool Parallel = true;
    public bool Replay = true;
    public bool Repeatable;
    public bool FailureTolerant;

    /// <summary>The tool's default permission action (<c>allow</c>, <c>ask</c>, <c>deny</c>); empty declares none.</summary>
    public string Permission = "";

    /// <summary>The title a conversation offers the tool's permission under; null when it is never offered.</summary>
    public string? RuleTitle;

    public string TypeDisplay = "";
    public string ArgsDisplay = "";
    public string Namespace = "";
    public List<string> Containers = new List<string>();
    public string TypeName = "";
    public string FilePath = "";
    public int Position;
    public Location Location = Location.None;
    public Location NameLocation = Location.None;
    public bool IsPartial;
    public bool DerivesFromBase;
    public bool UsesConstructor;
    public bool IsNoArguments;
    public List<ArgInfo> Args = new List<ArgInfo>();
    public List<Diagnostic> Problems = new List<Diagnostic>();
}

/// <summary>A skill's frontmatter, as far as the build checks it.</summary>
internal sealed class SkillInfo
{
    public string Path = "";
    public string Name = "";
    public List<KeyValuePair<string, Location>> AllowedTools = new List<KeyValuePair<string, Location>>();
}
