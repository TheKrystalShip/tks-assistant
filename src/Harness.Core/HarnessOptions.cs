namespace TheKrystalShip.Harness;

/// <summary>Which base prompt file a model gets: the first rule whose <see cref="Match"/> the model id contains.</summary>
public sealed class BasePromptRule
{
    /// <summary>A substring of the backend's model id, compared without regard to case.</summary>
    public string Match { get; set; } = "";

    /// <summary>A file in the prompts directory.</summary>
    public string File { get; set; } = "";
}

/// <summary>The harness's own configuration. Bound from <c>Harness</c>.</summary>
public sealed class HarnessOptions
{
    public const string Section = "Harness";

    /// <summary>The address the harness listens on. Loopback by default; listening on the LAN is a deployment's choice.</summary>
    public string Listen { get; set; } = "http://127.0.0.1:8082";

    /// <summary>
    /// The plugin key file: one <c>&lt;plugin-id&gt; &lt;key&gt;</c> per line, <c>#</c> comments and blank
    /// lines ignored, read again whenever the file changes.
    /// </summary>
    public string PluginKeysPath { get; set; } = "/etc/tks-assistant/plugin-keys";

    /// <summary>
    /// The name this harness gives itself in a conversation's <c>moved</c> entries: <c>server</c> on a host, and
    /// on a phone the install's id. A conversation names the harness it runs on, and a harness starts no turn on
    /// one that names another.
    /// </summary>
    public string Home { get; set; } = DefaultHome;

    /// <summary>The name a host's harness gives itself.</summary>
    public const string DefaultHome = "server";

    /// <summary>The directory the base prompt files are read from. Blank means <c>prompts</c> beside the binary.</summary>
    public string? PromptsDirectory { get; set; }

    /// <summary>
    /// The base prompt per model family, in the order they are tried. Empty uses the built-in table (a
    /// model id containing <c>gemma</c> reads <c>base.gemma.md</c>).
    /// </summary>
    public List<BasePromptRule> BasePrompts { get; set; } = [];

    /// <summary>The base prompt file of a model that matches no rule.</summary>
    public string DefaultBasePrompt { get; set; } = "base.default.md";

    /// <summary>The most frames a turn's log holds; the oldest are dropped past it.</summary>
    public int MaxLogFrames { get; set; } = 2000;

    /// <summary>The most events a person's event log holds; the oldest are dropped past it.</summary>
    public int MaxPersonEvents { get; set; } = 500;

    /// <summary>How long a finished turn's log, and the message id that opened it, are kept; also how long a person's idle event log is.</summary>
    public TimeSpan LogRetention { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The most base64 bytes of spoken audio the logs of finished turns hold in all. Past it the oldest
    /// finished turns' logs are dropped whole, as if their retention had expired. A running turn is never
    /// dropped.
    /// </summary>
    public long AudioRetentionBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>
    /// How long a running turn with nobody attached to its stream is kept before it is cancelled. A
    /// reattach within it keeps the turn alive.
    /// </summary>
    public TimeSpan DisconnectGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>What a message may carry, and how long an upload no turn named is kept.</summary>
    public Attachments.AttachmentOptions Attachments { get; set; } = new();

    /// <summary>How long a stream may be silent before it carries a heartbeat.</summary>
    public TimeSpan Heartbeat { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a tool call may go without an answer or a progress report before the model is given an
    /// error instead, for a tool whose profile names no timeout of its own.
    /// </summary>
    public TimeSpan DefaultToolTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How many turns may wait behind the running one on a conversation before a new one is refused.</summary>
    public int MaxQueuedTurnsPerConversation { get; set; } = 3;

    /// <summary>How many registered profiles of one plugin are kept; the least recently used are dropped past it.</summary>
    public int MaxProfilesPerPlugin { get; set; } = 8;

    /// <summary>How often the backend is asked whether it restarted. Zero turns the check off.</summary>
    public TimeSpan BackendCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The share of a slot's window the notes of the person block may take, by an estimate of 3.5 characters a
    /// token. Notes past it are counted in a closing line instead of listed.
    /// </summary>
    public double MemoryIndexShare { get; set; } = 0.06;

    /// <summary>Whether the <c>fetch_url</c> tool may fetch anything; off answers every call with a refusal.</summary>
    public bool FetchEnabled { get; set; } = true;

    /// <summary>The most characters of a fetched page the model is given; past it the head and the tail are returned.</summary>
    public int FetchResultChars { get; set; } = 8000;

    /// <summary>The most bytes read from a fetched page before the read stops.</summary>
    public int FetchMaxBytes { get; set; } = 1_000_000;

    /// <summary>How long one fetch may take, redirects included.</summary>
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most redirects one fetch follows.</summary>
    public int FetchMaxRedirects { get; set; } = 5;

    /// <summary>Hosts <c>fetch_url</c> may reach, each with its subdomains; empty allows any host the address guard permits.</summary>
    public List<string> FetchAllowedHosts { get; set; } = [];

    /// <summary>Hosts <c>fetch_url</c> never reaches, each with its subdomains. Wins over <see cref="FetchAllowedHosts"/>.</summary>
    public List<string> FetchDeniedHosts { get; set; } = [];

    /// <summary>The most tools <c>tool_search</c> returns.</summary>
    public int ToolSearchResults { get; set; } = 8;

    /// <summary>The note a turn carries when its reply is about to be spoken.</summary>
    public string VoiceStyleNote { get; set; } =
        "The reply will be spoken aloud: answer in short, plain sentences, with no markdown, lists or tables.";
}
