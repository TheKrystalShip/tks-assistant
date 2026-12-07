namespace TheKrystalShip.Assistant.Front;

/// <summary>
/// What the front is configured with (the <c>Front</c> section): the harness it calls, the identity provider it signs
/// people in through, the agents it opens and the sites that reach it.
/// </summary>
public sealed class FrontOptions
{
    public const string Section = "Front";

    /// <summary>The address the front serves.</summary>
    public string Listen { get; set; } = "http://127.0.0.1:8083";

    /// <summary>The harness, which the front reaches over loopback.</summary>
    public HarnessLinkOptions Harness { get; set; } = new();

    /// <summary>The identity provider, and the <c>assistant</c> client the front exchanges tokens as.</summary>
    public AuthLinkOptions Auth { get; set; } = new();

    /// <summary>The agents the front opens, by agent id: each is one product's assistant and one site that reaches it.</summary>
    public Dictionary<string, FrontAgentOptions> Agents { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The directory the front keeps its own state in: the notification history and push subscriptions, the VAPID keys
    /// and the people it follows. Blank keeps none, and with none notifications are off.
    /// </summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>
    /// The absolute address the front is served at, such as <c>https://assistant.example.com</c>. A notification's Allow
    /// and Reject buttons post to <c>{PublicBaseUrl}/push/actions/{handle}</c>. Blank sends notifications without buttons.
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>How long before an exchanged token expires the front stops using it and exchanges the site's token again.</summary>
    public TimeSpan ExchangeSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most sign-ins the front remembers at once; the oldest are forgotten past it.</summary>
    public int MaxRememberedSignIns { get; set; } = 10_000;

    /// <summary>How often the front asks the harness whether a person's grant stands, at most.</summary>
    public TimeSpan GrantCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a grant goes without being started or used before the front starts it again with the person's token.</summary>
    public TimeSpan GrantRenewAfter { get; set; } = TimeSpan.FromHours(12);

    /// <summary>How long a person goes unseen before the front stops following their event stream.</summary>
    public TimeSpan WatchRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Notifications for what happens while a person is away.</summary>
    public PushOptions Push { get; set; } = new();
}

/// <summary>Where the harness is, and the key the front presents to it.</summary>
public sealed class HarnessLinkOptions
{
    /// <summary>Where the harness listens, such as <c>http://127.0.0.1:8082</c>.</summary>
    public string Address { get; set; } = "http://127.0.0.1:8082";

    /// <summary>The front's key in the harness's front-keys file. Sent as a bearer token and never logged.</summary>
    public string Key { get; set; } = "";
}

/// <summary>The identity provider and the <c>assistant</c> application's confidential client.</summary>
public sealed class AuthLinkOptions
{
    /// <summary>The provider's address, such as <c>https://auth.example.com</c>.</summary>
    public string Address { get; set; } = "";

    /// <summary>The <c>assistant</c> client's id.</summary>
    public string ClientId { get; set; } = "assistant";

    /// <summary>The client's secret. Held in the environment, never in a log.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>The <c>assistant</c> application's audience: what a site's token is exchanged for.</summary>
    public string Audience { get; set; } = "assistant";
}

/// <summary>One agent, and the site that embeds its chat.</summary>
public sealed class FrontAgentOptions
{
    /// <summary>The audience of the product's access tokens: a site's token carrying it opens this agent and no other.</summary>
    public string Audience { get; set; } = "";

    /// <summary>
    /// The product's application id at the identity provider. A site's token listing <c>{Application}:assistant.review</c>
    /// may read other people's conversations with this agent.
    /// </summary>
    public string Application { get; set; } = "";

    /// <summary>The product site's origin (scheme, host and port), which the front's CORS allows.</summary>
    public string Origin { get; set; } = "";

    /// <summary>
    /// The site's name as a person reads it, such as <c>Control Panel</c> or <c>Cinema</c>: what an answer sent from this
    /// site's chat records as where it came from. Blank records no source.
    /// </summary>
    public string SiteName { get; set; } = "";

    /// <summary>
    /// Where opening a notification about a conversation takes the person on the site, <c>{conversationId}</c> replaced by
    /// the conversation's id.
    /// </summary>
    public string ConversationPath { get; set; } = "/?conversation={conversationId}";

    /// <summary>
    /// Where opening a notification about a memory entry takes the person on the site, <c>{key}</c> replaced by the entry's
    /// key: the chat opens its Memory panel at the entry.
    /// </summary>
    public string MemoryPath { get; set; } = "/?memory={key}";

    /// <summary>The action that opens this agent to a person at all.</summary>
    internal string UseAction => $"{Application}:assistant.use";

    /// <summary>The action that opens review for this agent.</summary>
    internal string ReviewAction => $"{Application}:assistant.review";

    /// <summary>The action that lets a person manage this agent's knowledge: confirm, write and remove its sections.</summary>
    internal string KnowledgeAction => $"{Application}:assistant.knowledge";

    /// <summary>The address on the site that opens a conversation.</summary>
    internal string ConversationUrl(string conversationId) =>
        Origin.TrimEnd('/') + ConversationPath.Replace("{conversationId}", Uri.EscapeDataString(conversationId), StringComparison.Ordinal);

    /// <summary>The address on the site that opens a memory entry.</summary>
    internal string MemoryUrl(string key) =>
        Origin.TrimEnd('/') + MemoryPath.Replace("{key}", Uri.EscapeDataString(key), StringComparison.Ordinal);
}

/// <summary>How the notification for what happens while a person is away behaves.</summary>
public sealed class PushOptions
{
    /// <summary>Whether a person is told at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The VAPID <c>sub</c> claim: a stable contact URI identifying who is sending, a <c>mailto:</c> or <c>https:</c> URI
    /// (RFC 8292 §2.1).
    /// </summary>
    public string Subject { get; set; } = "https://github.com/TheKrystalShip";

    /// <summary>The file holding the VAPID key pair. Blank keeps <c>vapid.json</c> in <see cref="FrontOptions.DataDirectory"/>.</summary>
    public string VapidKeysPath { get; set; } = "";

    /// <summary>How long after a person's last open stream closes they still count as present, and so are not notified.</summary>
    public int PresenceGraceSeconds { get; set; } = 20;

    /// <summary>How often the front looks again at what the harness owes a person that it could not tell or record.</summary>
    public int PollSeconds { get; set; } = 5;
}
