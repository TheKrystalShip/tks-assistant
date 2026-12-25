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

    /// <summary>
    /// How long opening a connection to an agent may take, its program's start included, before the call that needed it
    /// fails.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after a definition could not be read the harness tries again. While nobody answers at all it tries sooner: a
    /// second after the first failure, then twice as long each time, up to this.
    /// </summary>
    public TimeSpan DefinitionRetry { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest a definition is trusted without being read again, whatever its server's <c>ttlMs</c> says.</summary>
    public TimeSpan DefinitionTtlCap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the harness looks for work it is to start itself: queued input and unfinished turns.</summary>
    public TimeSpan WorkInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// One agent: a product's assistant, reached over Streamable HTTP at <see cref="Url"/>, or a program of this machine the
/// harness starts as its child and speaks to over stdio (<see cref="Command"/>). An agent with neither has no server: an
/// in-process host runs its tools.
/// </summary>
public sealed class AgentOptions
{
    /// <summary>What a person is shown.</summary>
    public string Name { get; set; } = "";

    /// <summary>The address of the agent's MCP endpoint, such as <c>https://galley.example.com/mcp</c>.</summary>
    public string Url { get; set; } = "";

    /// <summary>Headers sent on every request to the agent's server, by name, such as a key the server takes. Never logged.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Where the headers of each call are asked for (<see cref="Agent.Contracts.AgentHeadersRequest"/>): an <c>http://</c>
    /// address, or <c>unix:</c> and a socket's path. Empty sends <see cref="Headers"/> alone, and the harness acts for every
    /// person at the agent.
    /// </summary>
    public string HeaderSource { get; set; } = "";

    /// <summary>
    /// The program the agent is, started by the harness as its child and spoken to over its standard input and output. The
    /// harness starts it when a call first needs it and again after it exits, and ends it when the harness stops.
    /// </summary>
    public string Command { get; set; } = "";

    /// <summary>The arguments <see cref="Command"/> is started with.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>
    /// Variables set in the program's environment, over the harness's own. The program inherits the harness's environment
    /// less the harness's settings: every variable whose name holds the configuration's <c>__</c> separator after its first
    /// character, and every <c>ASPNETCORE_</c> one, is left out, so the keys the harness holds never reach an agent.
    /// </summary>
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The directory the program starts in. Empty starts it in the harness's own.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>
    /// Whether a conversation a person deletes is erased with its files. Off, it leaves their list and stays, for the people the
    /// product lets review conversations.
    /// </summary>
    public bool EraseDeleted { get; set; }

    /// <summary>The most bytes one person's files may take under the agent; absent, there is no limit.</summary>
    public long? PersonBytes { get; set; }

    /// <summary>Whether the agent has a server the harness calls, over HTTP or stdio.</summary>
    internal bool HasServer => Url.Length > 0 || Command.Length > 0;

    /// <summary>Whether the agent is a program the harness starts.</summary>
    internal bool IsProgram => Command.Length > 0;

    /// <summary>What is wrong with the agent's configuration, or null when nothing is.</summary>
    internal string? Problem =>
        Url.Length > 0 && Command.Length > 0 ? "names both a Url and a Command"
        : Command.Length > 0 && (Headers.Count > 0 || HeaderSource.Length > 0) ? "is a Command, which takes no Headers or HeaderSource"
        : Command.Length == 0 && (Arguments.Count > 0 || Environment.Count > 0 || WorkingDirectory.Length > 0)
            ? "gives Arguments, Environment or a WorkingDirectory without a Command"
        : null;
}
