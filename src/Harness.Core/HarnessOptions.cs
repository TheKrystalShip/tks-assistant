namespace TheKrystalShip.Harness;

/// <summary>The harness's own configuration. Bound from <c>Harness</c>.</summary>
public sealed class HarnessOptions
{
    public const string Section = "Harness";

    /// <summary>The address the harness listens on. Loopback by default; listening on the LAN is a deployment's choice.</summary>
    public string Listen { get; set; } = "http://127.0.0.1:8082";

    /// <summary>
    /// The front's key file: one <c>&lt;name&gt; &lt;key&gt;</c> per line, <c>#</c> comments and blank
    /// lines ignored, read again whenever the file changes. A key identifies the front that calls the harness;
    /// the agent and the person each request acts for are named in the request.
    /// </summary>
    public string FrontKeysPath { get; set; } = "/etc/tks-assistant/front-keys";

    /// <summary>The directory the base prompt files are read from. Blank means <c>prompts</c> beside the binary.</summary>
    public string? PromptsDirectory { get; set; }

    /// <summary>The most frames a turn's log holds; the oldest are dropped past it.</summary>
    public int MaxLogFrames { get; set; } = 2000;

    /// <summary>
    /// An instant every clock of the harness reads as now, written ISO-8601 with its offset
    /// (<c>2026-11-20T16:05:00+01:00</c>), read once at startup; unset, the clocks read the system's time. The time
    /// stands still at it: a behaviour suite's turns read the same time on every run and in every case. Waits and timers
    /// still run on the system's time, so nothing waits on it forever, and a schedule due after it never comes due.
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

    /// <summary>How long a stream may be silent before it carries a heartbeat.</summary>
    public TimeSpan Heartbeat { get; set; } = TimeSpan.FromSeconds(10);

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

    /// <summary>How many turns may wait behind the running one on a conversation before a new one is refused.</summary>
    public int MaxQueuedTurnsPerConversation { get; set; } = 3;

    /// <summary>How many profiles of one agent are kept; the least recently used are dropped past it.</summary>
    public int MaxProfilesPerAgent { get; set; } = 8;

    /// <summary>How often the backend is asked whether it restarted. Zero turns the check off.</summary>
    public TimeSpan BackendCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The share of a slot's window the notes of the person block may take, by an estimate of 3.5 characters a
    /// token. Notes past it are counted in a closing line instead of listed.
    /// </summary>
    public double MemoryIndexShare { get; set; } = 0.06;

    /// <summary>
    /// The share of a slot's window one <c>recall</c> result may take, by the same estimate: how many matches a search
    /// lists, and how much of an entry one read returns before it says where to read on.
    /// </summary>
    public double RecallShare { get; set; } = 0.08;

    /// <summary>
    /// How many saved entries that bear on a message the turn's reminder shows beside it, best first, so the model reads
    /// them without calling <c>recall</c>. Zero shows none.
    /// </summary>
    public int MemoryMatchLimit { get; set; } = 3;

    /// <summary>
    /// The deployment's own least cosine an entry's vector must reach with a request's to be found by meaning, beside the
    /// reminder and by <c>recall</c>, whatever the model. None uses the floor tks-embedding ships for the model, and a
    /// model it ships none for is searched by words alone.
    /// </summary>
    public double? MemoryMatchFloor { get; set; }

    /// <summary>
    /// How many sections of the agent's knowledge the turn's reminder shows beside a message, each whole, best first. Zero
    /// shows none. A limit of its own keeps the knowledge and the person's memory from crowding each other out.
    /// </summary>
    public int KnowledgeMatchLimit { get; set; } = 2;

    /// <summary>
    /// The deployment's own least cosine a section of the knowledge's vector must reach with a request's to be found by
    /// meaning, whatever the model; none uses the floor tks-embedding ships for the model.
    /// </summary>
    public double? KnowledgeMatchFloor { get; set; }

    /// <summary>
    /// Whether a database whose memory the harness searched in tables of its own keeps those vectors as it moves into the
    /// engine's index (<see cref="Person.MemoryIndexMove"/>): an app's, where embedding everything again takes hours on
    /// battery. A host embeds again.
    /// </summary>
    public bool KeepVectorsOnIndexMove { get; set; }

    /// <summary>
    /// How many files of an indexed mount the turn's reminder shows beside a message, best first, in a block of their own
    /// after the memory's. Zero shows none.
    /// </summary>
    public int FileMatchLimit { get; set; } = 3;

    /// <summary>The most changed files one page of <c>files_changes</c> carries; a mount with more answers them in pages.</summary>
    public int FileChangesPage { get; set; } = 500;

    /// <summary>
    /// The least cosine a picture's own vector must reach with a request's to be found by meaning. Measured with
    /// EmbeddingGemma 2's text-and-vision build (<c>tools/photo-check</c>): every request that matches nothing scored at most
    /// 0.722 against any picture and every right screenshot, named by a value in it, at least 0.724. A floor is the
    /// embedding model's own and says nothing matches; it does not pick the right picture.
    /// </summary>
    public double FilePictureFloor { get; set; } = 0.723;

    /// <summary>
    /// The least cosine the vector of a file's name and text (a document's opening text, a picture's description) must
    /// reach with a request's to be found by meaning; the memory's floor, text against text, with the same model.
    /// </summary>
    public double FileTextFloor { get; set; } = 0.70;

    /// <summary>
    /// Whether the image reader writes a description of each picture of an indexed mount (the slow pass of the index), which
    /// the search by words reads and the person sees. Off, a picture has a description only when the person writes one. The
    /// host's switch: an app sets it from the person's own.
    /// </summary>
    public bool DescribePictures { get; set; }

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

    /// <summary>The note a turn carries when its reply is about to be spoken.</summary>
    public string VoiceStyleNote { get; set; } =
        "The reply will be spoken aloud: answer in short, plain sentences, with no markdown, lists or tables.";
}
