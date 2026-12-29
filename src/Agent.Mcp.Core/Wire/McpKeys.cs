namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// Every key the assistant's MCP conventions add to MCP's own, all under one prefix. A reader ignores a key it
/// does not know. Authority: <c>kgsm-docs/reference/assistant-mcp.md</c>.
/// </summary>
public static class McpKeys
{
    /// <summary>The prefix of every key.</summary>
    public const string Prefix = "com.thekrystalship/";

    /// <summary>The agent's settings, in the <c>_meta</c> of <c>server/discover</c>.</summary>
    public const string Agent = Prefix + "agent";

    /// <summary>How the harness runs a tool, in the <c>_meta</c> of each tool of <c>tools/list</c>.</summary>
    public const string Tool = Prefix + "tool";

    /// <summary>The call's provenance, in the <c>_meta</c> of every <c>tools/call</c> the harness sends.</summary>
    public const string Call = Prefix + "call";

    /// <summary>What only the person's surface reads, in the <c>_meta</c> of a call's result.</summary>
    public const string Result = Prefix + "result";

    /// <summary>The permission ask, in the <c>_meta</c> of an elicitation. An elicitation without it is a question.</summary>
    public const string Permission = Prefix + "permission";

    /// <summary>An event type's title, in the <c>_meta</c> of its <c>events/list</c> entry.</summary>
    public const string Event = Prefix + "event";

    /// <summary>The key of an error's <c>data</c> saying the request state is no longer usable.</summary>
    public const string AskExpired = Prefix + "ask-expired";

    /// <summary>The method of the notification that a turn which called the agent has ended (<see cref="Mcp.TurnEnded"/>).</summary>
    public const string TurnEnded = "notifications/" + Prefix + "turn-ended";

    /// <summary>
    /// The method of the notification by which an agent that is a program says that something it told the progress of has changed, so that a
    /// monitor of it looks now and not when it is due.
    /// </summary>
    public const string LookAgain = "notifications/" + Prefix + "look-again";

    /// <summary>The property of an ask's requested schema the harness answers in.</summary>
    public const string ReplyProperty = "reply";

}
