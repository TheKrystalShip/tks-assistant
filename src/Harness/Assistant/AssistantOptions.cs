namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The agents the harness serves (<c>Assistant</c> section). An agent is one product's assistant, read from the product's MCP
/// server and called with the headers its configuration gives.
/// </summary>
public sealed class AssistantOptions
{
    public const string Section = "Assistant";

    /// <summary>The agents the harness serves, by agent id (<c>galley</c>, <c>moviebot</c>, <c>kgsm</c>).</summary>
    public Dictionary<string, AgentOptions> Agents { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the harness reads the agents' definitions and starts the work its conversations hold by itself, in the
    /// background. Off leaves both to whoever calls them, which a test of either does.
    /// </summary>
    public bool Background { get; set; } = true;

    /// <summary>How long before a header source's headers stop holding the harness stops using them and asks again.</summary>
    public TimeSpan HeadersSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a refusal by a header source is kept before the source is asked again for the same person.</summary>
    public TimeSpan RefusalTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long after a definition could not be read the harness tries again.</summary>
    public TimeSpan DefinitionRetry { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest a definition is trusted without being read again, whatever its server's <c>ttlMs</c> says.</summary>
    public TimeSpan DefinitionTtlCap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the harness looks for work it is to start itself: queued input, schedule wakes and unfinished turns.</summary>
    public TimeSpan WorkInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>One agent: a product's assistant.</summary>
public sealed class AgentOptions
{
    /// <summary>What a person is shown.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The address of the agent's MCP endpoint, such as <c>https://galley.example.com/mcp</c>. An agent with none has no server:
    /// an in-process host runs its tools.
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>Headers sent on every request to the agent's server, by name, such as a key the server takes. Never logged.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Where the headers of each call are asked for (<see cref="Agent.Contracts.AgentHeadersRequest"/>): an <c>http://</c>
    /// address, or <c>unix:</c> and a socket's path. Empty sends <see cref="Headers"/> alone, and the harness acts for every
    /// person at the agent.
    /// </summary>
    public string HeaderSource { get; set; } = "";
}
