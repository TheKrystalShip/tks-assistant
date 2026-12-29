namespace TheKrystalShip.Harness;

/// <summary>The harness's own configuration. Bound from <c>Harness</c>.</summary>
public sealed class HarnessOptions
{
    public const string Section = "Harness";

    /// <summary>
    /// The address the harness listens on: a loopback <c>http://</c> address, or <c>unix:</c> and a socket's path, whose
    /// directory decides which accounts reach it. The agent and the person each request acts for are named in the request.
    /// </summary>
    public string Listen { get; set; } = "http://127.0.0.1:8082";

    /// <summary>The directory the base prompt files are read from. Blank means <c>prompts</c> beside the binary.</summary>
    public string? PromptsDirectory { get; set; }

    /// <summary>The most a turn's log holds; the oldest are dropped past it.</summary>
    public int MaxTurnEvents { get; set; } = 2000;

    /// <summary>
    /// An instant every clock of the harness reads as now, written ISO-8601 with its offset
    /// (<c>2026-11-20T16:05:00+01:00</c>), read once at startup; unset, the clocks read the system's time. The time
    /// stands still at it: a behaviour suite's turns read the same time on every run and in every case. Waits and timers
    /// still run on the system's time, so nothing waits on it forever, and a monitor due after it never comes due.
    /// </summary>
    public DateTimeOffset? FixedTime { get; set; }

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

    /// <summary>What a message may carry, and how long an upload no turn named is kept.</summary>
    public Attachments.AttachmentOptions Attachments { get; set; } = new();

    /// <summary>
    /// How long a tool call may go without an answer or a progress report before the model is given an
    /// error instead, for a tool whose profile names no timeout of its own.
    /// </summary>
    public TimeSpan DefaultToolTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After how many turns the person started in a conversation its memory is reviewed in the background; zero turns the
    /// review off.
    /// </summary>
    public int MemoryReviewEvery { get; set; } = 10;

    /// <summary>
    /// Whether a newly saved line is held against the saved lines nearest to it, and those it makes untrue get a last day
    /// (<see cref="Person.OutdatedLines"/>). Off by default: the question is measured on the model it is asked of (<c>tools/memory-change</c>).
    /// </summary>
    public bool MemoryChanges { get; set; }

    /// <summary>How many turns may wait behind the running one on a conversation before a new one is refused.</summary>
    public int MaxQueuedTurnsPerConversation { get; set; } = 3;

    /// <summary>How many profiles of one agent are kept; the least recently used are dropped past it.</summary>
    public int MaxProfilesPerAgent { get; set; } = 8;

    /// <summary>
    /// How often the backend is asked whether it restarted; one that does not answer, as while it loads its model, is asked several
    /// times a second. Zero turns the check off.
    /// </summary>
    public TimeSpan BackendCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The share of a slot's window the notes of the person block may take, by an estimate of 3.5 characters a
    /// token. Notes past it are counted in a closing line instead of listed.
    /// </summary>
    public double MemoryIndexShare { get; set; } = 0.06;

    /// <summary>
    /// The share of a slot's window one <c>recall</c> result may take, by the same estimate: how many matches a search
    /// lists, and how much of an entry one read returns before it says where to read on. The excerpts of a
    /// <c>search_conversations</c> result take the same share, by an estimate that counts dense text as dense.
    /// </summary>
    public double RecallShare { get; set; } = 0.08;

    /// <summary>
    /// How many saved entries that bear on a message the turn's reminder shows beside it, best first, so the model reads
    /// them without calling <c>recall</c>. Zero shows none.
    /// </summary>
    public int MemoryMatchLimit { get; set; } = 3;

    /// <summary>
    /// Whether a message of few words ("and the phone number?") is searched once more, read together with the person's message before it.
    /// Off, it finds what its own words and meaning find.
    /// </summary>
    public bool MemoryFollowUps { get; set; } = true;

    /// <summary>
    /// The deployment's own least cosine an entry's vector must reach with a request's to be found by meaning, beside the
    /// reminder and by <c>recall</c>, whatever the model. None uses the floor tks-embedding ships for the model, and a
    /// model it ships none for is searched by words alone.
    /// </summary>
    public double? MemoryMatchFloor { get; set; }

    /// <summary>
    /// How many passages of the agent's knowledge the turn's reminder shows beside a message, each whole, best first (and
    /// as many lines for pictures and other files). Zero shows none. A limit of its own keeps the knowledge and the person's memory from crowding each other out.
    /// </summary>
    public int KnowledgeMatchLimit { get; set; } = 2;

    /// <summary>
    /// Whether the directories added to an agent's knowledge are the person's own, on the computer the harness runs on, as in an app for one
    /// person. They are then shown by the paths the system knows them by, each passage beside a message under its file's; <c>recall</c> finds
    /// files, by their names too; the folders are watched; and no more than <see cref="PersonFilesAtOnce"/> passages get a vector
    /// unasked (<see cref="Knowledge.PersonFiles"/>). No picture of them is described.
    /// </summary>
    public bool PersonFiles { get; set; }

    /// <summary>The most passages of a person's files that get their vectors by themselves; when more wait, all of them wait for the person.</summary>
    public int PersonFilesAtOnce { get; set; } = 50;

    /// <summary>
    /// The deployment's own least cosine a passage of the knowledge's vector must reach with a request's to be found by
    /// meaning, whatever the model; none uses the floor tks-embedding ships for the model, and a model with none puts no
    /// passage beside a message.
    /// </summary>
    public double? KnowledgeMatchFloor { get; set; }

    /// <summary>
    /// The least cosine the vector of a file (a video, a document with no text of its own, any file found by its details)
    /// must reach to stand beside a message as a line. No default: a model with no floor puts no file beside a message.
    /// </summary>
    public double? KnowledgeFileFloor { get; set; }

    /// <summary>
    /// The least cosine a picture's own vector must reach to stand beside a message as a line. No default: a model with no
    /// floor puts no picture beside a message.
    /// </summary>
    public double? KnowledgePictureFloor { get; set; }

    /// <summary>
    /// How often a host reads the agents' knowledge again (reconciles every source, embeds what waits, describes the pictures
    /// that wait while the language model is idle), and sooner after a page changes a source. An app asks for each pass itself. Zero runs
    /// no pass of its own.
    /// </summary>
    public TimeSpan KnowledgeReadInterval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How many times in a row the image reader may fail on pictures before a pass gives up for now.</summary>
    public int KnowledgePictureFailures { get; set; } = 3;

    /// <summary>
    /// The most tokens one description of a picture runs to. A reading that reaches it is kept as far as it went: 9 of 85
    /// readings in the measurement ran on to the cap.
    /// </summary>
    public int FileDescriptionTokens { get; set; } = 700;

    /// <summary>
    /// How often a host with an embedding model embeds the memory entries that wait for a vector, so an entry is found by
    /// meaning this long after it is written at most. An app in whose process the harness runs asks for it itself.
    /// </summary>
    public TimeSpan MemoryEmbedInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a host looks for pictures people shared into their memory that have not been read, and reads them while the
    /// language model is idle. An app in whose process the harness runs asks for each reading itself. Zero reads none.
    /// </summary>
    public TimeSpan MemoryReadInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often a reading asks a picture a person kept again for its numbers alone, to mark the ones it cannot be sure of
    /// (<see cref="Person.Doubt"/>). Each is a request with the picture. An app that reads on a phone's own model sets 0, which asks none.
    /// </summary>
    public int MemorySecondReadings { get; set; } = 3;

    /// <summary>The most tokens a reading of what a person kept runs to: a full page of a letter fits in it.</summary>
    public int MemoryReadingTokens { get; set; } = 2000;

    /// <summary>
    /// Whether the harness keeps private entries: true only where its host seals an entry before writing it and opens it
    /// when <c>recall</c> asks (<c>memory.open</c>), as an app does with a key of the device's. A harness whose host holds
    /// no such key refuses a private write, since a key the server held would protect nothing from the server.
    /// </summary>
    public bool PrivateMemory { get; set; }

    /// <summary>
    /// Whether a reply that stops on a promise or an offer to look something up is sent back for the model to look
    /// instead (the deferred-look check). It reads the reply's words, so an offer that is the right answer ("once the
    /// server is started I can check its console") is sent back too; off leaves such replies as the model wrote them.
    /// </summary>
    public bool DeferredLookCheck { get; set; } = true;

    /// <summary>Whether the <c>webfetch</c> tool may fetch anything; off answers every call with a refusal.</summary>
    public bool FetchEnabled { get; set; } = true;

    /// <summary>The most characters of a fetched page the model is given; past it the head and the tail are returned.</summary>
    public int FetchResultChars { get; set; } = 8000;

    /// <summary>The most bytes read from a fetched page before the read stops.</summary>
    public int FetchMaxBytes { get; set; } = 1_000_000;

    /// <summary>How long one fetch may take, redirects included.</summary>
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most redirects one fetch follows.</summary>
    public int FetchMaxRedirects { get; set; } = 5;

    /// <summary>Hosts <c>webfetch</c> may reach, each with its subdomains; empty allows any host the address guard permits.</summary>
    public List<string> FetchAllowedHosts { get; set; } = [];

    /// <summary>Hosts <c>webfetch</c> never reaches, each with its subdomains. Wins over <see cref="FetchAllowedHosts"/>.</summary>
    public List<string> FetchDeniedHosts { get; set; } = [];

    /// <summary>The most tools <c>tool_search</c> returns, each with its full definition.</summary>
    public int ToolSearchResults { get; set; } = 5;

    /// <summary>The monitors: how often a monitor polls, how long it watches, and how many stand.</summary>
    public Monitors.MonitorOptions Monitor { get; set; } = new();

    /// <summary>Which tools are offered when no operator has switched them for an agent.</summary>
    public Profiles.ToolSwitchOptions Tools { get; set; } = new();

    /// <summary>The shell: whether the harness has one, where its commands run and what bounds them.</summary>
    public Shell.ShellOptions Shell { get; set; } = new();

    /// <summary>The search of a person's past conversations: whether it runs, and whether its matches are read beside a message.</summary>
    public Past.PastOptions PastConversations { get; set; } = new();

    /// <summary>The hooks: whether operators may write scripts, and where those run.</summary>
    public Hooks.HookOptions Hooks { get; set; } = new();

    /// <summary>
    /// How long a voice session may go with no call from its client before it ends as gone (a page closed without saying so).
    /// Zero never ends one: an app's process is its session's life.
    /// </summary>
    public TimeSpan VoiceGone { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The end-of-turn probability from the speech daemon at or above which the harness takes what a voice session heard as a
    /// finished turn (0 to 1). Below it the utterance is held for the segment that continues it.
    /// </summary>
    public double VoiceEndOfTurnThreshold { get; set; } = 0.7;

    /// <summary>How long the voice must stop for a client that sends segments to cut one, in milliseconds; handed to the client in the session.</summary>
    public int VoiceStopMs { get; set; } = 200;

    /// <summary>
    /// How long a client that sends segments stays quiet after a held utterance or a provisional turn before it settles it, in
    /// milliseconds; handed to the client in the session.
    /// </summary>
    public int VoiceFallbackMs { get; set; } = 2000;

    /// <summary>
    /// The length of joined audio at which a held utterance is routed as complete and final whatever the verdict: the
    /// listener's ceiling for one utterance.
    /// </summary>
    public TimeSpan VoiceCeiling { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The note a turn carries when its reply is about to be spoken.</summary>
    public string VoiceStyleNote { get; set; } =
        "The reply will be spoken aloud: answer in short, plain sentences, with no markdown, lists or tables.";
}
