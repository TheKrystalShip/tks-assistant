namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The harness's side of the assistant service (<c>Assistant</c> section): the identity provider it acts through and the
/// agents it serves. An agent is one product's assistant, read from the product's MCP server.
/// </summary>
public sealed class AssistantOptions
{
    public const string Section = "Assistant";

    /// <summary>How the harness reaches the identity provider as the <c>assistant</c> application's confidential client.</summary>
    public AuthOptions Auth { get; set; } = new();

    /// <summary>The agents the harness serves, by agent id (<c>galley</c>, <c>moviebot</c>, <c>kgsm</c>).</summary>
    public Dictionary<string, AgentOptions> Agents { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the harness reads the agents' definitions and starts the work its conversations hold by itself, in the
    /// background. Off leaves both to whoever calls them, which a test of either does.
    /// </summary>
    public bool Background { get; set; } = true;

    /// <summary>
    /// Where the standing grants are kept: a file of its own, readable by the harness's account alone. Empty keeps it
    /// beside the conversation database.
    /// </summary>
    public string GrantsPath { get; set; } = "";

    /// <summary>
    /// How long a grant goes without the identity provider renewing it before the harness renews it on its next use. The
    /// provider also counts every product token it mints from the grant as a use, so this only rotates the refresh token.
    /// </summary>
    public TimeSpan GrantRenewAfter { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a person's entitlement is trusted before the identity provider is asked again; at most a minute.</summary>
    public TimeSpan EntitlementTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long before a product token expires the harness stops using it and mints another.</summary>
    public TimeSpan TokenSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long after a definition could not be read the harness tries again.</summary>
    public TimeSpan DefinitionRetry { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest a definition is trusted without being read again, whatever its server's <c>ttlMs</c> says.</summary>
    public TimeSpan DefinitionTtlCap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the harness looks for work it is to start itself: queued input, schedule wakes and unfinished turns.</summary>
    public TimeSpan WorkInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>The identity provider (tks-auth) and the <c>assistant</c> client the harness authenticates as.</summary>
public sealed class AuthOptions
{
    /// <summary>The provider's address, such as <c>https://auth.example.com</c>.</summary>
    public string Address { get; set; } = "";

    /// <summary>The <c>assistant</c> client's id.</summary>
    public string ClientId { get; set; } = "assistant";

    /// <summary>The client's secret. Held in the environment or a file of the service's own, never in a log.</summary>
    public string ClientSecret { get; set; } = "";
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

    /// <summary>The audience of the product's access tokens: what a token for the agent's server is minted for.</summary>
    public string Audience { get; set; } = "";

    /// <summary>The product's application id at the identity provider, whose <c>assistant.use</c> action opens the agent.</summary>
    public string Application { get; set; } = "";
}
