using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

// The bodies and frames the front and the harness exchange once an agent's definition is read. They follow
// the compatibility rule of PluginProfile: a reader ignores every property it does not know, and a
// field added to any type has a default that means "as before". The members have public setters for the
// reason the profile's do. docs/harness-protocol.md is the prose of this contract.

/// <summary>The paths of the harness's routes, so the front's client and the harness cannot disagree on one.</summary>
public static class HarnessRoutes
{
    /// <summary><c>GET</c>: whether the harness is up. It names no agent.</summary>
    public const string Health = "/health";

    /// <summary>
    /// <c>POST</c>: stops everything the agent does, for whomever: its running and waiting turns are cancelled and what its
    /// conversations' inboxes hold is dropped.
    /// </summary>
    public const string Halt = "/halt";

    /// <summary>
    /// <c>GET</c>, upgraded to a websocket: the harness as an agent of the Agent Client Protocol. The opener's messages are binary,
    /// each an <see cref="AcpOpening"/> and the first of the connection one of them; the client's are text, each a message of the protocol.
    /// </summary>
    public const string Acp = "/acp";

    /// <summary><c>GET</c>: the rules a person's turns run under and their saved approvals (<see cref="PermissionList"/>).</summary>
    public static string Permissions(string subject) => $"/people/{Uri.EscapeDataString(subject)}/permissions";

    /// <summary><c>DELETE</c>: removes a saved approval.</summary>
    public static string Approval(string subject, string id) => $"{Permissions(subject)}/{Uri.EscapeDataString(id)}";

    /// <summary>
    /// <c>PUT</c>: whether a rule of <see cref="AlwaysAskRules"/> that may be switched off for a project asks there
    /// (<see cref="AlwaysAskPost"/>).
    /// </summary>
    public static string AlwaysAsk(string subject, string rule) => $"{Permissions(subject)}/always/{Uri.EscapeDataString(rule)}";

    /// <summary><c>GET</c>: the notices of a person that are due (<see cref="NoticeList"/>).</summary>
    public static string Notices(string subject) => $"/people/{Uri.EscapeDataString(subject)}/notices";

    /// <summary>
    /// <c>POST</c>: the agent's header source says it can act for the person again, so the work held by a lasting refusal
    /// (<see cref="AgentRefusal.Lasting"/>) goes on. Answered <c>204</c>.
    /// </summary>
    public static string Resume(string subject) => $"/people/{Uri.EscapeDataString(subject)}/resume";

    /// <summary><c>PUT</c>: records a notice as told. Idempotent.</summary>
    public static string NoticeTold(string subject, string noticeId) =>
        $"{Notices(subject)}/{Uri.EscapeDataString(noticeId)}/told";

    /// <summary><c>GET</c>: the harness's backend, scheduler, profiles and per-plugin usage.</summary>
    public const string Status = "/status";

    /// <summary>The jobs the assistant's models do and what fills each.</summary>
    public const string Models = "/models";

    /// <summary><c>GET</c>: how another company's agent stands that answers in place of the language model (<see cref="OutsideStatus"/>); <c>204</c> where none does.</summary>
    public const string Outside = "/outside";

    /// <summary><c>GET</c>: what speech can do now, measured without loading the models.</summary>
    public const string Speech = "/speech";

    /// <summary><c>POST</c>: a surface says speech is about to be wanted.</summary>
    public const string SpeechWake = "/speech/wake";

    /// <summary><c>POST</c>: a recording (16 kHz mono 16-bit PCM) in, the words out.</summary>
    public const string SpeechTranscribe = "/speech/transcribe";

    /// <summary><c>POST</c>: a few seconds of a voice channel (16 kHz mono 16-bit PCM) in, timed tokens out.</summary>
    public const string SpeechScan = "/speech/scan";

    /// <summary><c>POST</c>: a line of text in, audio out.</summary>
    public const string SpeechSay = "/speech/say";

    /// <summary>
    /// The request header of a transcription that carries the live vocabulary: the base64url (no padding)
    /// of a UTF-8 JSON array of strings.
    /// </summary>
    public const string SpeechVocabularyHeader = "X-Speech-Vocabulary";

    /// <summary><c>GET</c>: the commands the harness answers to.</summary>
    public const string Commands = "/commands";

    /// <summary><c>GET</c>: the agent's tool catalog, the same for every person.</summary>
    public const string Tools = "/tools";

    /// <summary>
    /// <c>GET</c>: every tool the agent's model may be offered, with the operators' switch of each (<see cref="ToolSwitchList"/>).
    /// An operator's route, marked with <see cref="OperatorHeader"/>.
    /// </summary>
    public const string ToolSwitches = "/tools/switches";

    /// <summary>
    /// <c>PUT</c>: switches one tool of the agent on or off (<see cref="ToolSwitchSet"/>, answered with <see cref="ToolSwitchList"/>),
    /// from each conversation's next turn. An operator's route, marked with <see cref="OperatorHeader"/>.
    /// </summary>
    public static string ToolSwitchOf(string tool) => $"{ToolSwitches}/{Uri.EscapeDataString(tool)}";

    /// <summary>
    /// <c>GET</c>: the agent's hooks (<see cref="HookList"/>). <c>POST</c>: writes one (<see cref="HookWrite"/>). An operator's
    /// routes, marked with <see cref="OperatorHeader"/>, as is every route of a hook.
    /// </summary>
    public const string Hooks = "/hooks";

    /// <summary>
    /// <c>PUT</c>: switches a hook on or off (<see cref="HookSet"/>), from each conversation's next turn. <c>DELETE</c>: removes one an
    /// operator wrote. Each is answered with <see cref="HookList"/>.
    /// </summary>
    public static string HookOf(string name) => $"{Hooks}/{Uri.EscapeDataString(name)}";

    /// <summary><c>PUT</c>: writes an operator's hook again (<see cref="HookWrite"/>, answered with <see cref="HookList"/>).</summary>
    public static string HookTextOf(string name) => $"{HookOf(name)}/text";

    /// <summary><c>POST</c>: tries a hook as it stands in a form (<see cref="HookTry"/>, answered with <see cref="HookTried"/>); nothing is kept.</summary>
    public const string HookTrial = "/hooks/try";

    /// <summary><c>GET</c>: the agent's skills without their instructions, the same for every person.</summary>
    public const string Skills = "/skills";

    /// <summary>
    /// The request header with which the front marks the caller of an operator's route (the knowledge, the tool switches) an
    /// operator of the host: its value is the operator's subject, percent-encoded. The harness refuses such a route without it.
    /// </summary>
    public const string OperatorHeader = "X-Assistant-Operator";

    /// <summary><c>GET</c>: the agent's knowledge sources (<see cref="KnowledgeSourceList"/>); the root of every knowledge route.</summary>
    public const string Knowledge = "/knowledge";

    /// <summary><c>GET</c>: every agent of the host and what its knowledge holds (<see cref="KnowledgeAgentList"/>); a route of the harness's own, with no agent header.</summary>
    public const string KnowledgeAgents = "/knowledge/agents";

    /// <summary><c>GET</c>: the machine's directories under <c>?path=</c> (<see cref="KnowledgeBrowse"/>).</summary>
    public const string KnowledgeBrowsePath = "/knowledge/browse";

    /// <summary><c>POST</c>: adds a directory (<see cref="KnowledgeDirectoryAdd"/>, <see cref="KnowledgeSource"/>).</summary>
    public const string KnowledgeDirectories = "/knowledge/directories";

    /// <summary><c>DELETE</c>: removes an added directory from the knowledge; the agent's folder is never removed.</summary>
    public static string KnowledgeSourceOf(string source) => $"{Knowledge}/sources/{Uri.EscapeDataString(source)}";

    /// <summary><c>POST</c>: reads a source again, or one file (<see cref="KnowledgePath"/>).</summary>
    public static string KnowledgeSourceRead(string source) => $"{KnowledgeSourceOf(source)}/read";

    /// <summary><c>GET</c>: a folder of a source (<see cref="KnowledgeEntryList"/>; query <c>path</c>, <c>offset</c>, <c>limit</c>).</summary>
    public static string KnowledgeEntries(string source) => $"{KnowledgeSourceOf(source)}/entries";

    /// <summary><c>GET</c>: one document, by <c>?path=</c> (<see cref="KnowledgeDocument"/>).</summary>
    public static string KnowledgeDocumentOf(string source) => $"{KnowledgeSourceOf(source)}/document";

    /// <summary><c>PUT</c>: sets the labels of a source, folder or document (<see cref="KnowledgeLabels"/>).</summary>
    public static string KnowledgeSourceLabels(string source) => $"{KnowledgeSourceOf(source)}/labels";

    /// <summary><c>POST</c>: takes a file or folder out of the knowledge, leaving it on disk (<see cref="KnowledgePath"/>).</summary>
    public static string KnowledgeSourceRemove(string source) => $"{KnowledgeSourceOf(source)}/remove";

    /// <summary><c>POST</c>: puts a removed file or folder back (<see cref="KnowledgePath"/>).</summary>
    public static string KnowledgeSourcePutBack(string source) => $"{KnowledgeSourceOf(source)}/put-back";

    /// <summary><c>PUT</c>: an operator's description of a file (<see cref="KnowledgeDescription"/>); <c>DELETE</c> deletes it, by <c>?path=</c>.</summary>
    public static string KnowledgeSourceDescription(string source) => $"{KnowledgeSourceOf(source)}/description";

    /// <summary><c>POST</c>: a new folder of the agent's folder (<see cref="KnowledgePath"/>).</summary>
    public const string KnowledgeFolderFolders = "/knowledge/folder/folders";

    /// <summary><c>POST</c> writes a new Markdown document, <c>PUT</c> replaces one (<see cref="KnowledgeDocumentWrite"/>, <see cref="KnowledgeDocumentRow"/>).</summary>
    public const string KnowledgeFolderDocuments = "/knowledge/folder/documents";

    /// <summary><c>POST</c>: a file's bytes into the agent's folder, by <c>?folder=&amp;name=</c>, at most <see cref="KnowledgeUploads.MaxBytes"/>.</summary>
    public const string KnowledgeFolderUpload = "/knowledge/folder/upload";

    /// <summary><c>GET</c>: what the index holds of a person's own folders (<see cref="KnowledgeFiles"/>).</summary>
    public const string KnowledgeFilesPath = "/knowledge/files";

    /// <summary><c>PUT</c>: how near a passage has to come to stand beside a message (<see cref="KnowledgeMatch"/>), until the harness ends.</summary>
    public const string KnowledgeMatchPath = "/knowledge/match";

    /// <summary><c>POST</c> begins the run that indexes all that waits, <c>DELETE</c> stops it; both answer as <see cref="KnowledgeFilesPath"/> does.</summary>
    public const string KnowledgeIndexPath = "/knowledge/index";

    /// <summary><c>PUT</c>: writes a draft (<see cref="KnowledgeWrite"/>, <see cref="KnowledgeSection"/>).</summary>
    public static string KnowledgeDraftOf(string key) => $"{KnowledgeDraftList}/{Uri.EscapeDataString(key)}";

    /// <summary>
    /// Any knowledge route as an operator reaches it for a named agent: the front sends it to the harness as the route itself,
    /// with the agent in the agent header. <paramref name="route"/> is the route's path, <c>/knowledge</c> and the rest.
    /// </summary>
    public static string KnowledgeOfAgent(string agent, string route) =>
        $"{KnowledgeAgents}/{Uri.EscapeDataString(agent)}{route[Knowledge.Length..]}";

    /// <summary><c>GET</c>: the write-ups waiting for confirmation (<c>KnowledgeDrafts</c>).</summary>
    public const string KnowledgeDraftList = "/knowledge/drafts";

    /// <summary><c>PUT</c> writes a confirmed section (<c>KnowledgeWrite</c>); <c>DELETE</c> removes it.</summary>
    public static string KnowledgeEntry(string key) => $"{Knowledge}/{Uri.EscapeDataString(key)}";

    /// <summary><c>POST</c>: confirms a write-up (<see cref="KnowledgeConfirm"/>).</summary>
    public static string KnowledgeWriteUpConfirm(string id) => $"{KnowledgeWriteUpPath(id)}/confirm";

    /// <summary><c>DELETE</c>: discards every draft of a write-up.</summary>
    public static string KnowledgeWriteUpPath(string id) => $"{Knowledge}/write-ups/{Uri.EscapeDataString(id)}";

    /// <summary><c>GET</c>: the bounds a memory is written within.</summary>
    public const string MemoryLimits = "/memories/limits";

    /// <summary><c>POST</c>: runs a command.</summary>
    public static string Command(string name) => $"/commands/{Uri.EscapeDataString(name)}";

    /// <summary><c>GET</c> lists a person's conversations under the plugin; <c>POST</c> starts one.</summary>
    public static string Conversations(string subject) => $"/people/{Uri.EscapeDataString(subject)}/conversations";

    /// <summary>
    /// <c>GET</c>: what the harness keeps of a person under the agent (<see cref="PersonHoldings"/>); <c>DELETE</c> erases all of
    /// it and answers what is still there. What the person set about themselves stays.
    /// </summary>
    public static string Holdings(string subject) => $"/people/{Uri.EscapeDataString(subject)}/holdings";

    /// <summary><c>GET</c>: a conversation's history (<see cref="ConversationHistory"/>).</summary>
    public static string Conversation(string subject, string conversationId) =>
        $"{Conversations(subject)}/{Uri.EscapeDataString(conversationId)}";

    /// <summary><c>GET</c>: the commands that run in a conversation (<see cref="ShellCommandList"/>).</summary>
    public static string ConversationShell(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/shell";

    /// <summary>
    /// <c>GET</c>: what one of the conversation's commands printed after a point (<see cref="ShellOutputPart"/>).
    /// </summary>
    public static string ShellCommand(string subject, string conversationId, string commandId) =>
        $"{ConversationShell(subject, conversationId)}/{Uri.EscapeDataString(commandId)}";

    /// <summary><c>POST</c>: branches a conversation; the answer is the new conversation.</summary>
    public static string Branches(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/branches";

    /// <summary><c>GET</c>: the people who have talked to the plugin's assistant.</summary>
    public const string ReviewPeople = "/review/people";

    /// <summary>
    /// <c>GET</c>: the plugin's conversations across people, newest activity first. The query takes
    /// <c>person</c>, <c>from</c>, <c>until</c> (ISO 8601), <c>deleted</c> (<see cref="ReviewDeleted"/>),
    /// <c>limit</c> and <c>offset</c>.
    /// </summary>
    public const string ReviewConversations = "/review/conversations";

    /// <summary><c>GET</c>: one conversation of one person, in full, hidden or not.</summary>
    public static string ReviewConversation(string subject, string conversationId) =>
        $"/review/people/{Uri.EscapeDataString(subject)}/conversations/{Uri.EscapeDataString(conversationId)}";

    /// <summary><c>GET</c>: the plugin's usage over a window; the query takes <c>from</c> and <c>until</c>.</summary>
    public const string ReviewUsage = "/review/usage";

    /// <summary><c>GET</c>: the person's turns that have not ended.</summary>
    /// <summary>A conversation's inbox: the messages it holds, not yet delivered.</summary>
    public static string Inbox(string subject, string conversationId) => Conversation(subject, conversationId) + "/inbox";

    /// <summary>One input of a conversation's inbox, changed between steer and queue or cancelled.</summary>
    public static string InboxInput(string subject, string conversationId, string inputId) =>
        Inbox(subject, conversationId) + "/" + Uri.EscapeDataString(inputId);

    /// <summary><c>POST</c>: records a person's verdict on a turn of the conversation.</summary>
    public static string Feedback(string subject, string conversationId, long recordId) =>
        $"{Conversation(subject, conversationId)}/turns/{recordId}/feedback";

    /// <summary><c>POST</c>: compacts a conversation now.</summary>
    public static string Compact(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/compact";

    /// <summary><c>GET</c>: what is in the conversation's context window now, itemized (<see cref="ContextBreakdown"/>).</summary>
    public static string ConversationContext(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/context";

    /// <summary>
    /// <c>POST</c>: reads the conversation's next request ahead of the person's message (<see cref="ConversationWarming"/>).
    /// </summary>
    public static string ConversationWarm(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/warm";

    /// <summary><c>GET</c>: the changes and edits of a person's conversation not decided yet, with their payloads.</summary>
    public static string Changes(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/changes";

    /// <summary>
    /// <c>GET</c>: what the assistant knows about the person, as the calling plugin reads it; <c>PUT</c> and
    /// <c>DELETE</c> on <see cref="PersonFact"/> set and clear a field.
    /// </summary>
    public static string Person(string subject) => $"/people/{Uri.EscapeDataString(subject)}/profile";

    /// <summary><c>PUT</c>: sets a field of the person's profile; <c>DELETE</c>: clears it.</summary>
    public static string PersonFact(string subject, string key) => $"{Person(subject)}/{Uri.EscapeDataString(key)}";

    /// <summary><c>GET</c>: the presets a picture may be drawn in and the bounds of a job.</summary>
    public static string ImagePresets(string subject) => $"/people/{Uri.EscapeDataString(subject)}/images/presets";

    /// <summary><c>POST</c>: submits a picture job; <c>DELETE</c> on <see cref="Image"/> withdraws it.</summary>
    public static string Images(string subject) => $"/people/{Uri.EscapeDataString(subject)}/images";

    /// <summary><c>DELETE</c>: withdraws a job that has not drawn its picture.</summary>
    public static string Image(string subject, string imageId) => $"{Images(subject)}/{Uri.EscapeDataString(imageId)}";

    /// <summary><c>GET</c>: the pictures a conversation still holds.</summary>
    public static string ConversationImages(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/images";

    /// <summary><c>GET</c>: a picture's bytes.</summary>
    public static string ConversationImage(string subject, string conversationId, string imageId) =>
        $"{ConversationImages(subject, conversationId)}/{Uri.EscapeDataString(imageId)}";

    /// <summary><c>POST</c>: keeps a picture with the conversation.</summary>
    public static string KeepImage(string subject, string conversationId, string imageId) =>
        ConversationImage(subject, conversationId, imageId) + "/keep";

    /// <summary><c>POST</c>: deletes a picture at once.</summary>
    public static string DiscardImage(string subject, string conversationId, string imageId) =>
        ConversationImage(subject, conversationId, imageId) + "/discard";

    /// <summary><c>GET</c>: a picture of a conversation under review, as its bytes.</summary>
    public static string ReviewImage(string subject, string conversationId, string imageId) =>
        $"{ReviewConversation(subject, conversationId)}/images/{Uri.EscapeDataString(imageId)}";

    /// <summary><c>GET</c> lists a person's memories, from every plugin.</summary>
    public static string Memories(string subject) => $"/people/{Uri.EscapeDataString(subject)}/memories";

    /// <summary>The bytes of the file <paramref name="fileId"/> kept with the memory <paramref name="key"/>.</summary>
    public static string MemoryFile(string subject, string key, string fileId) =>
        $"{Memories(subject)}/{Uri.EscapeDataString(key)}/files/{Uri.EscapeDataString(fileId)}";

    /// <summary><c>PUT</c> writes one memory of a person; <c>DELETE</c> forgets it.</summary>
    public static string Memory(string subject, string key) => $"{Memories(subject)}/{Uri.EscapeDataString(key)}";

    /// <summary><c>GET</c> answers how the search of the person's past conversations stands, <c>PUT</c> switches it (<see cref="Agent.Contracts.PastConversations"/>).</summary>
    public static string PastConversations(string subject) => $"/people/{Uri.EscapeDataString(subject)}/past-conversations";

    /// <summary><c>POST</c> answers the day a reading of the memory <paramref name="key"/> proposed (<see cref="MemoryProposalAnswer"/>).</summary>
    public static string MemoryProposal(string subject, string key) => $"{Memory(subject, key)}/proposal";

    /// <summary>Ends a memory entry today: <c>POST</c>, answered with the entry.</summary>
    public static string MemoryEnd(string subject, string key) => $"{Memory(subject, key)}/end";
}

/// <summary>The error codes of a refusal body (<see cref="HarnessError.Error"/>).</summary>
public static class HarnessErrors
{
    /// <summary>The request names no agent, or one this harness does not serve.</summary>
    public const string AgentUnknown = "agent-unknown";

    /// <summary>The agent's server cannot be reached or has served no definition yet.</summary>
    public const string AgentUnavailable = "agent-unavailable";

    /// <summary>The request is not one its caller may make, such as a change to the knowledge with no operator named.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>
    /// The request came from a page in a browser (it carries an <c>Origin</c>) or names a host that is not this machine's
    /// loopback: the harness answers only programs on its own machine.
    /// </summary>
    public const string NotLocal = "not-local";

    /// <summary>The profile hash is not registered; the agent's definition is read again and the request is sent again.</summary>
    public const string ProfileUnknown = "profile-unknown";

    /// <summary>The profile failed validation; <see cref="HarnessError.Problems"/> names each fault.</summary>
    public const string ProfileInvalid = "profile-invalid";

    /// <summary>The request body is missing a required field or holds an unusable one.</summary>
    public const string BadRequest = "bad-request";

    /// <summary><see cref="TurnRequest.RewindThrough"/> names no turn the conversation holds.</summary>
    public const string RewindUnknown = "rewind-unknown";

    /// <summary>What was to be written new already stands.</summary>
    public const string Conflict = "conflict";

    /// <summary>The person's files take as much as they may under the agent.</summary>
    public const string StorageFull = "storage-full";

    /// <summary>The conversation's inbox holds as many inputs as it may.</summary>
    public const string QueueFull = "queue-full";

    /// <summary>A resume asked for a conversation whose last turn has ended: it holds no unfinished turn.</summary>
    public const string NothingToResume = "nothing-to-resume";

    /// <summary>A continuation asked for a conversation whose last turn is not interrupted.</summary>
    public const string NothingToContinue = "nothing-to-continue";

    /// <summary>A queued input's turn was asked for, and the inbox no longer holds the input.</summary>
    public const string InputUnknown = "input-unknown";

    /// <summary>The queued input was a wake for followed work, and nothing of it is left to tell: it was told meanwhile, or stopped.</summary>
    public const string NothingToTell = "nothing-to-tell";

    /// <summary>The queued input was put there by nobody, and waits for the model, which has lent the graphics card.</summary>
    public const string ModelAway = "model-away";

    /// <summary>A resume asked for a conversation a turn is running or waiting on.</summary>
    public const string TurnRunning = "turn-running";

    /// <summary>No undecided change waits under that handle in the person's conversation.</summary>
    public const string ConfirmationUnknown = "confirmation-unknown";

    /// <summary>The change was already decided.</summary>
    public const string ConfirmationHandled = "confirmation-handled";

    /// <summary>The change belongs to another person; it stays standing.</summary>
    public const string ConfirmationForeign = "confirmation-foreign";

    /// <summary>No such turn, or the turn belongs to another plugin.</summary>
    public const string TurnUnknown = "turn-unknown";

    /// <summary>No such tool call on the turn.</summary>
    public const string CallUnknown = "call-unknown";

    /// <summary>The call is no longer waiting for an answer: it was answered, timed out or its turn ended.</summary>
    public const string CallClosed = "call-closed";

    /// <summary>The turn has no ask of that id, or it is not the person's.</summary>
    public const string PermissionUnknown = "permission-unknown";

    /// <summary>The ask was already answered.</summary>
    public const string PermissionReplied = "permission-replied";

    /// <summary>The model backend could not serve the request.</summary>
    public const string BackendUnavailable = "backend-unavailable";

    /// <summary>The harness has no base prompt to build the profile's prompt on; an operator has to repair the install.</summary>
    public const string PromptUnavailable = "prompt-unavailable";

    /// <summary>There is no daemon, model or card to do what a speech route asked.</summary>
    public const string SpeechUnavailable = "speech-unavailable";

    /// <summary>The daemon was asked and could not do it.</summary>
    public const string SpeechFailed = "speech-failed";

    /// <summary>The person has no open voice session: an utterance or a keep-alive reached none.</summary>
    public const string VoiceClosed = "voice-closed";

    /// <summary>The agent's definition turns the person's memory off, so nothing new is written to it.</summary>
    public const string MemoryOff = "memory-off";

    /// <summary>The harness searches no past conversations here, so their search cannot be switched.</summary>
    public const string PastConversationsOff = "past-conversations-off";

    /// <summary>The conversation, turn record, memory or command named in the route does not exist for this plugin and person.</summary>
    public const string NotFound = "not-found";

    /// <summary>The host draws no pictures, or the person's plugin did not vouch for them.</summary>
    public const string ImagesUnavailable = "images-unavailable";

    /// <summary>
    /// The upload, or a message's files together, cannot be taken; <see cref="HarnessError.Message"/> says why
    /// in words for the person, and how to make it fit where it can.
    /// </summary>
    public const string AttachmentRefused = "attachment-refused";
}

/// <summary>The body of every refusal the harness answers.</summary>
public sealed record HarnessError
{
    /// <summary>One of <see cref="HarnessErrors"/>.</summary>
    public string Error { get; set; } = "";

    /// <summary>Each fault of a request that failed validation; absent otherwise.</summary>
    public IReadOnlyList<string>? Problems { get; set; }

    /// <summary>A sentence for a log; a plugin acts on <see cref="Error"/>.</summary>
    public string? Message { get; set; }
}

/// <summary>The person a turn is for, as the plugin has verified them.</summary>
public sealed record TurnPerson
{
    /// <summary>The tks-auth subject. Memory is keyed by it.</summary>
    public string Subject { get; set; } = "";

    /// <summary>For display and attribution only; never authority.</summary>
    public string DisplayName { get; set; } = "";
}

/// <summary>What this turn chooses for itself.</summary>
public sealed record TurnSwitches
{
    /// <summary>Whether the model reasons before answering; absent uses the harness's default.</summary>
    public bool? Think { get; set; }

    /// <summary>Whether the reply is about to be spoken aloud, which asks for short plain sentences.</summary>
    public bool? VoiceStyle { get; set; }
}

/// <summary>The body of <c>POST /turns</c>.</summary>
public sealed record TurnRequest
{
    /// <summary>
    /// A key the plugin makes up for this message. Sending the same one again does not start a second
    /// turn; it reattaches to the first.
    /// </summary>
    public string MessageId { get; set; } = "";

    /// <summary>The profile the turn runs under, named by its content hash; blank runs it under the agent's current profile.</summary>
    public string ProfileHash { get; set; } = "";

    /// <summary>The plugin's own id for the conversation; the harness files the history under the plugin and this.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>Who asked.</summary>
    public TurnPerson Person { get; set; } = new();

    /// <summary>
    /// What was asked. Empty is allowed when <c>answers</c> or <c>attachments</c> carries the message, and on a
    /// request that resumes a turn, which has its prompt already.
    /// </summary>
    public string Prompt { get; set; } = "";

    /// <summary>
    /// Continues the conversation's unfinished turn (a turn that has steps and no end, which this harness started and
    /// which no turn follows) from its steps instead of starting a turn: the prompt, answers and attachments are the
    /// unfinished turn's and the request carries none of its own. A call that has a recorded result does not run again;
    /// a call without one is reported to the model as cut off. A conversation with no such turn is
    /// <c>409 nothing-to-resume</c>, and one a turn runs on is <c>409 turn-running</c>. Absent or false starts a
    /// turn, which ends the unfinished turn this harness started as interrupted, when it is the conversation's last.
    /// </summary>
    public bool Resume { get; set; }

    /// <summary>
    /// Continues the conversation's last turn with a turn of its own, which has no prompt: the last turn is an interrupted
    /// turn, or an unfinished turn another harness started. The turn is written by this harness under its own key and
    /// names the turn it continues (<c>continues</c>). The conversation's last turn being any other is
    /// <c>409 nothing-to-continue</c>, and one a turn runs on is <c>409 turn-running</c>. The prompt, answers and
    /// attachments are empty on a continuation, and it may not be sent with <see cref="Resume"/>.
    /// </summary>
    public bool Continue { get; set; }

    /// <summary>
    /// The person's answers to the questions the previous turn asked (the turn ended on them). The
    /// harness writes them into the message the model reads, after the prompt, so a client may send them
    /// with an empty prompt. Absent or empty when the message is not an answer.
    /// </summary>
    public IReadOnlyList<QuestionAnswer>? Answers { get; set; }

    /// <summary>
    /// The files the person sent with the message, by the ids their uploads answered
    /// (<c>POST /people/{subject}/attachments</c>), in the order they attached them. Each is the person's
    /// own, uploaded through the calling plugin, and named by no other conversation. Absent or empty
    /// attaches nothing.
    /// </summary>
    public IReadOnlyList<string>? Attachments { get; set; }

    /// <summary>The turn's switches.</summary>
    public TurnSwitches Switches { get; set; } = new();

    /// <summary>
    /// Whether the reply is read aloud as it is written: the harness wakes the speech daemon when the turn
    /// starts and sends an <c>audio.delta</c> frame for each sentence. On a host without speech the turn
    /// runs as an unspoken one.
    /// </summary>
    public bool Speak { get; set; }

    /// <summary>
    /// Whether the person may draw pictures on this turn, which the front decides from the person's actions. The
    /// model is offered <c>generate_image</c> only when it is set.
    /// </summary>
    public bool MayDraw { get; set; }

    /// <summary>
    /// Whether the person is one of the host's operators and manages the agent's knowledge, which the front decides from the
    /// person's actions. A skill's <c>write_knowledge</c> is refused naming the operators unless it is set.
    /// </summary>
    public bool MayManageKnowledge { get; set; }

    /// <summary>The format spoken audio is sent in, one of <see cref="SpeechFormats"/>; <c>wav</c> for a browser, <c>pcm</c> for a voice channel.</summary>
    public string SpeechFormat { get; set; } = SpeechFormats.Wav;

    /// <summary>
    /// The IANA time zone id (<c>Europe/Madrid</c>) of the person's clock, the one their device's tools write times
    /// in. The reminder states the time, and the person's block dates a memory, in this zone. Absent uses the
    /// person's <c>time-zone</c> profile field when it names a zone, and after that the harness host's. An id the
    /// harness does not know is <c>400 bad-request</c>.
    /// </summary>
    public string? TimeZone { get; set; }

    /// <summary>
    /// How the message reaches a conversation a turn runs on, one of <see cref="InputDeliveries"/>: <c>steer</c> delivers
    /// it into the running turn before its next model call, <c>queue</c> holds it for a turn of its own after the running
    /// one. Absent queues. A message with attachments or answers is queued whatever this says. On a conversation nothing
    /// runs on, the message starts its turn at once and this changes nothing.
    /// </summary>
    public string? Delivery { get; set; }

    /// <summary>
    /// Starts the turn of a queued input (<see cref="QueuedWork"/>), which the conversation's inbox holds: the prompt,
    /// answers, attachments, switches and time zone are the input's, the context and rules the request's. The message id
    /// is the input's. An input the inbox no longer holds is <c>409 input-unknown</c>.
    /// </summary>
    public string? InputId { get; set; }

    /// <summary>
    /// Takes the conversation back before the turn starts: the <c>recordId</c> of the last turn it keeps, or <c>0</c> to keep
    /// none. The turns after it, the checkpoints and the steps stop reading in the conversation's history, replay and the
    /// model's context, and stay in the store. The harness stops the turns running or waiting on the conversation, records
    /// the rewind as the new turn begins, and the turn is the first after it. A value that names no turn the conversation
    /// holds (its own, or one it inherits through a branch's cut, and not one an earlier rewind took back) is
    /// <c>400 rewind-unknown</c>, and nothing is changed. A rewind is a turn of its own: it may not be sent with
    /// <c>resume</c>, <c>continue</c> or <c>inputId</c>, and it is never held in the inbox of a turn.
    /// Absent rewinds nothing.
    /// </summary>
    public long? RewindThrough { get; set; }
}

/// <summary>How an input reaches a conversation that a turn runs on, in <see cref="TurnRequest.Delivery"/>.</summary>
public static class InputDeliveries
{
    /// <summary>Into the running turn, before its next model call (Hermes's steer).</summary>
    public const string Steer = "steer";

    /// <summary>A turn of its own after the running one (OpenCode's queue), the default.</summary>
    public const string Queue = "queue";

    /// <summary>Whether <paramref name="delivery"/> is one of the deliveries.</summary>
    public static bool IsKnown(string? delivery) => delivery is Steer or Queue;
}

/// <summary>Token accounting for a model call, in tokens.</summary>
public sealed record TurnUsage
{
    /// <summary>The tokens of the prompt, cached ones included.</summary>
    public int PromptTokens { get; set; }

    /// <summary>The tokens the model generated.</summary>
    public int ResponseTokens { get; set; }
    public int UsedTokens { get; set; }
    public int ContextWindow { get; set; }
    public int RemainingTokens { get; set; }

    /// <summary>
    /// How many of <see cref="PromptTokens"/> the backend read from its cache; absent when the backend
    /// does not say, which is not the same as none.
    /// </summary>
    public int? CachedTokens { get; set; }
}

/// <summary>The body of <c>POST /turns/{turnId}/tools/{callId}</c>: the plugin's answer to a call.</summary>
public sealed record ToolResultPost
{
    /// <summary>What the model reads.</summary>
    public string Text { get; set; } = "";

    /// <summary>A structured result for the surface; opaque JSON, never shown to the model.</summary>
    public JsonElement? Card { get; set; }

    /// <summary>One line for the person's surface on what came of the call ("3 matches"), never shown to the model.</summary>
    public string? Outcome { get; set; }

    /// <summary>Whether the call failed. The model reads <see cref="Text"/> either way.</summary>
    public bool IsError { get; set; }

    /// <summary>
    /// Whether the turn ends once the round this call belongs to is over. It ends when every result of
    /// the round sets it.
    /// </summary>
    public bool Terminate { get; set; }

    /// <summary>How long the tool ran, as the plugin measured it; absent uses the harness's own measurement.</summary>
    public long? DurationMs { get; set; }

    /// <summary>
    /// The change the call made, which the person may undo, when it made one. Only a tool whose profile
    /// class is <c>reversible</c> may send one, and not on a result that sets <see cref="IsError"/>. The
    /// harness records it with the call and sends <c>tool.confirmation</c>.
    /// </summary>
    public PendingConfirmation? Pending { get; set; }

    /// <summary>
    /// A question the call puts to the person in place of a result, with what the tool needs once it is
    /// answered. The harness sends the questions as a <c>question</c> frame, ends the turn, and keeps the
    /// resume payload with the call in the conversation. Not on a result that sets <see cref="IsError"/>.
    /// </summary>
    public ToolAsk? Ask { get; set; }

    /// <summary>
    /// Whether the call was refused on a rule (the person may not do it) and not failed. Set together with <see cref="IsError"/>:
    /// a refusal is the answer to the call, so the loop guard does not count it as a failure of the tool.
    /// </summary>
    public bool Refused { get; set; }
}
