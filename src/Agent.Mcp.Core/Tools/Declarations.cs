
namespace TheKrystalShip.Agent.Mcp;

/// <summary>The class a tool is declared as; the harness counts and limits calls per class.</summary>
public enum ToolClass
{
    /// <summary>Reads state and changes nothing.</summary>
    Read,

    /// <summary>Looks something up in a corpus or on the web.</summary>
    Search,

    /// <summary>Fetches a document by address.</summary>
    Fetch,

    /// <summary>Changes something with no undo; an action that disturbs people asks first (<see cref="ToolContext.AskAsync"/>).</summary>
    Write,

    /// <summary>Makes a change that has a clean undo and reports it (<see cref="ToolContext.Changed"/>).</summary>
    Reversible,
}

/// <summary>The rule an ask comes to by default, the agent's rule for the tool's permission.</summary>
public enum ToolPermission
{
    /// <summary>The agent declares no rule; an ask with no other rule asks the person.</summary>
    None,

    /// <summary>The call goes on without asking, unless a later rule says otherwise.</summary>
    Allow,

    /// <summary>The person is asked, unless a rule or their saved approvals allow it.</summary>
    Ask,

    /// <summary>The call is refused without asking.</summary>
    Deny,
}

/// <summary>How the model comes to know a tool exists.</summary>
public enum ToolLoading
{
    /// <summary>Always offered.</summary>
    Core,

    /// <summary>Declared with every tool and reached through a skill that lists it: its first call before the skill or <c>tool_search</c> brought it in loads the skill, and one that changes something runs when it is made again.</summary>
    OnDemand,
}

/// <summary>
/// Declares a type as a tool of the agent. The type is <c>partial</c>, derives from
/// <see cref="AgentTool{TArgs}"/>, carries a <see cref="System.ComponentModel.DescriptionAttribute"/> and
/// declares no constructor. The package's source generator writes its constructor, its JSON schema, its
/// annotations and its <c>com.thekrystalship/tool</c> settings from this declaration, and the registration
/// <c>AddGeneratedTools()</c> on <see cref="IAgentToolRegistry"/>.
/// </summary>
/// <param name="name">What the model calls the tool: lowercase letters, digits and underscores.</param>
/// <param name="toolClass">The tool's class.</param>
/// <param name="loading">How the tool is offered.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AgentToolAttribute(string name, ToolClass toolClass, ToolLoading loading = ToolLoading.Core) : Attribute
{
    public string Name { get; } = name;

    public ToolClass Class { get; } = toolClass;

    public ToolLoading Loading { get; } = loading;

    /// <summary>
    /// How a person's surface titles one call, as a pattern filled from the call's arguments by their names on
    /// the wire: <c>{server}</c> is the value of the argument <c>server</c>, and a part in square brackets is
    /// left out when an argument it names is absent (<c>"Console of {server}[, run {run}]"</c>). Null names the
    /// call by the tool.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>The most characters of a result the model is shown; 0 leaves the harness default.</summary>
    public int ResultLimit { get; set; }

    /// <summary>The seconds a call may go without an answer or a progress notification; 0 leaves the harness default.</summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>Whether a call may run alongside other calls of the same round.</summary>
    public bool Parallel { get; set; } = true;

    /// <summary>Whether a call may run when the harness cannot say whether it ran, as after a reconnect.</summary>
    public bool Replay { get; set; } = true;

    /// <summary>Whether the tool is a poller, called again with the same arguments to watch something change.</summary>
    public bool Repeatable { get; set; }

    /// <summary>Whether a failure of the tool is a finding rather than a fault.</summary>
    public bool FailureTolerant { get; set; }

    /// <summary>Whether the tool is never offered to the model, as an undo tool is.</summary>
    public bool Hidden { get; set; }

    /// <summary>The agent's default rule for the tool's permission (its own name).</summary>
    public ToolPermission Permission { get; set; }

    /// <summary>
    /// How a person reads the tool's permission when a conversation offers to allow it (<c>Restart servers</c>). A tool
    /// whose <see cref="Permission"/> is <see cref="ToolPermission.Ask"/> and that has one is offered among the rules
    /// of every conversation.
    /// </summary>
    public string? RuleTitle { get; set; }

    /// <summary>Where the tool stands in the catalog. Tools with the same order stand in declaration order.</summary>
    public int Order { get; set; }
}

/// <summary>The arguments of a tool that takes none.</summary>
public sealed record NoArguments;

/// <summary>
/// Ends a call as a result the model reads, with <see cref="Exception.Message"/> as its text: what the person
/// lacks, or why nothing was done.
/// </summary>
public sealed class ToolRefusal(string message) : Exception(message);
