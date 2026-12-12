namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a tool's declaration says, as the generator writes it: the tool's name and description, its class, and
/// how the harness runs it.
/// </summary>
public sealed record AgentToolDeclaration
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public ToolClass Class { get; init; }
    public ToolLoading Loading { get; init; }
    public string? Title { get; init; }
    public int ResultLimit { get; init; }
    public int TimeoutSeconds { get; init; }
    public bool Parallel { get; init; } = true;
    public bool Replay { get; init; } = true;
    public bool Repeatable { get; init; }
    public bool FailureTolerant { get; init; }
    public bool Hidden { get; init; }
    public ToolPermission Permission { get; init; }
    public string? RuleTitle { get; init; }
    public int Order { get; init; }

    internal string ClassName => Class switch
    {
        ToolClass.Search => ToolClasses.Search,
        ToolClass.Fetch => ToolClasses.Fetch,
        ToolClass.Write => ToolClasses.Write,
        ToolClass.Reversible => ToolClasses.Reversible,
        _ => ToolClasses.Read,
    };

    internal ToolSettings ToSettings() => new()
    {
        Class = ClassName,
        CallTitle = string.IsNullOrWhiteSpace(Title) ? null : Title!.Trim(),
        Parallel = Parallel,
        Replay = Replay,
        ResultLimit = ResultLimit > 0 ? ResultLimit : null,
        TimeoutSeconds = TimeoutSeconds > 0 ? TimeoutSeconds : null,
        Deferred = Loading == ToolLoading.OnDemand,
        Repeatable = Repeatable,
        FailureTolerant = FailureTolerant,
        Hidden = Hidden,
    };

    /// <summary>The annotations of the class: read-only for a read, destructive for a write, neither for a reversible tool.</summary>
    internal (bool ReadOnly, bool? Destructive) Annotations => Class switch
    {
        ToolClass.Write => (false, true),
        ToolClass.Reversible => (false, false),
        _ => (true, null),
    };
}
