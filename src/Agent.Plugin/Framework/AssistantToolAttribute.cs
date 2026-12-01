namespace TheKrystalShip.Agent.Plugin;

/// <summary>The class a tool is declared as; the harness counts and limits calls per class.</summary>
public enum ToolClass
{
    /// <summary>Reads state and changes nothing.</summary>
    Read,

    /// <summary>Looks something up in a corpus or on the web; a query repeated within a message is refused.</summary>
    Search,

    /// <summary>Fetches a document by address; an address repeated within a message is refused.</summary>
    Fetch,

    /// <summary>Changes something with no undo; an action that disturbs people asks first (<see cref="ToolCall{TPrincipal}.AskAsync"/>).</summary>
    Write,

    /// <summary>
    /// Makes a change that has a clean undo, and leaves the person the choice to undo it later
    /// (<see cref="ToolCall{TPrincipal}.Changed"/>).
    /// </summary>
    Reversible,
}

/// <summary>What a tool's ask comes to by default, the profile's rule for its permission (<c>0110</c>).</summary>
public enum ToolPermission
{
    /// <summary>The profile declares no rule; an ask with no other rule asks the person.</summary>
    None,

    /// <summary>The call goes on without asking, unless the plugin's rules for the person or a deny say otherwise.</summary>
    Allow,

    /// <summary>The person is asked, unless the plugin's rules or their saved approvals allow it.</summary>
    Ask,

    /// <summary>The call is refused without asking.</summary>
    Deny,
}

/// <summary>How the model comes to know a tool exists.</summary>
public enum ToolLoading
{
    /// <summary>Always offered.</summary>
    Core,

    /// <summary>Kept out of the catalog and found through <c>tool_search</c>, or brought by a skill that lists it.</summary>
    OnDemand,
}

/// <summary>
/// Declares a type as a tool of the plugin: its name, its class and how it is loaded. The type is
/// <c>partial</c>, derives from <see cref="AssistantTool{TArgs, TPrincipal}"/> and carries a
/// <see cref="System.ComponentModel.DescriptionAttribute"/>, which is the description the model reads.
/// The package's source generator writes the argument schema, the argument reader and the registration
/// from it.
/// </summary>
/// <param name="name">What the model calls the tool: lowercase letters, digits and underscores.</param>
/// <param name="toolClass">The tool's class.</param>
/// <param name="loading">How the tool is offered.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AssistantToolAttribute(string name, ToolClass toolClass, ToolLoading loading = ToolLoading.Core) : Attribute
{
    public string Name { get; } = name;

    public ToolClass Class { get; } = toolClass;

    public ToolLoading Loading { get; } = loading;

    /// <summary>
    /// How a person's surface titles one call, as a pattern filled from the call's arguments by their
    /// names on the wire: <c>{server}</c> is the value of the argument <c>server</c>, and a part in square
    /// brackets is left out when an argument it names is absent (<c>"Console of {server}[, run {run}]"</c>).
    /// Never shown to the model. Null names the call by the tool.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>The most characters of a result the model is shown; 0 leaves the harness default.</summary>
    public int ResultLimit { get; set; }

    /// <summary>The seconds a call may stay unanswered before the harness answers it with a failure; 0 leaves the harness default.</summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>Whether a call may run alongside other calls of the same round.</summary>
    public bool Parallel { get; set; } = true;

    /// <summary>Whether a call may run when the harness cannot say whether it is still pending, as after a reconnect.</summary>
    public bool Replay { get; set; } = true;

    /// <summary>
    /// Whether the tool is a poller, called again with the same arguments to watch something change: the
    /// loop guard does not count an unchanged answer to it as a loop.
    /// </summary>
    public bool Repeatable { get; set; }

    /// <summary>
    /// Whether a failure of the tool is a finding rather than a fault (a check that reports a problem): failures
    /// of it with different arguments never make the loop guard stop the turn.
    /// </summary>
    public bool FailureTolerant { get; set; }

    /// <summary>
    /// The profile's default rule for the tool's permission (its own name): what <see cref="ToolCall{TPrincipal}.AskAsync"/>
    /// comes to when the plugin's rules for the person and their saved approvals say nothing.
    /// </summary>
    public ToolPermission Permission { get; set; }

    /// <summary>
    /// How a person reads the tool's permission when a conversation offers to allow it: <c>Restart servers</c>. A tool
    /// whose <see cref="Permission"/> is <see cref="ToolPermission.Ask"/> and that has one is offered among the rules of
    /// every conversation; one without is never offered, and always asks unless a rule or an approval allows it.
    /// </summary>
    public string? RuleTitle { get; set; }

    /// <summary>
    /// Where the tool stands in the catalog the model is offered. Tools with the same order stand in the
    /// order their types are declared (file path, then position).
    /// </summary>
    public int Order { get; set; }
}

/// <summary>
/// On a string argument: the value is kept exactly as the model wrote it, blank and surrounding spaces
/// included. Without it a string is trimmed and a blank one counts as absent.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class VerbatimAttribute : Attribute;

/// <summary>The arguments of a tool that takes none.</summary>
public sealed record NoArguments;
