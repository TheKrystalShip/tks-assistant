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

    /// <summary>How long a finished turn's log, and the message id that opened it, are kept.</summary>
    public TimeSpan LogRetention { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a running turn with nobody attached to its stream is kept before it is cancelled. A
    /// reattach within it keeps the turn alive.
    /// </summary>
    public TimeSpan DisconnectGrace { get; set; } = TimeSpan.FromSeconds(30);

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

    /// <summary>The note a turn carries when its reply is about to be spoken.</summary>
    public string VoiceStyleNote { get; set; } =
        "The reply will be spoken aloud: answer in short, plain sentences, with no markdown, lists or tables.";
}
