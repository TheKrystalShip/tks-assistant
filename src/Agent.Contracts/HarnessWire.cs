using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

// The bodies and frames the front and the harness exchange once an agent's definition is read. They follow
// the compatibility rule of PluginProfile: a reader ignores every property it does not know, and a
// field added to any type has a default that means "as before". The members have public setters for the
// reason the profile's do. docs/harness-protocol.md is the prose of this contract.

/// <summary>The paths of the harness's routes, so the front's client and the harness cannot disagree on one.</summary>
public static class HarnessRoutes
{
    /// <summary><c>GET</c>: whether the harness is up. The one route that needs no key.</summary>
    public const string Health = "/health";

    /// <summary><c>POST</c>: opens a turn and answers with its event stream.</summary>
    public const string Turns = "/turns";

    /// <summary>
    /// <c>POST</c>: stops everything the agent does, for whomever: its running and waiting turns are cancelled and what its
    /// conversations' inboxes hold is dropped.
    /// </summary>
    public const string Halt = "/halt";

    /// <summary><c>POST</c>: a completion with no tools.</summary>
    public const string Complete = "/complete";

    /// <summary><c>GET</c>: reattaches to a turn's stream, replaying the frames after <paramref name="after"/>.</summary>
    public static string Events(string turnId, long after = 0) =>
        $"/turns/{Uri.EscapeDataString(turnId)}/events?after={after}";

    /// <summary><c>DELETE</c>: cancels a turn.</summary>
    public static string Turn(string turnId) => $"/turns/{Uri.EscapeDataString(turnId)}";

    /// <summary><c>POST</c>: the person answers an ask of one of their turns (<see cref="PermissionReplyPost"/>).</summary>
    public static string PermissionReply(string subject, string turnId, string requestId) =>
        $"{PersonTurnCancel(subject, turnId)}/permissions/{Uri.EscapeDataString(requestId)}";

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

    /// <summary>
    /// <c>PUT</c> opens or moves the person's voice session (<see cref="VoiceOpen"/>, <see cref="VoiceSession"/>), <c>GET</c> reads
    /// it, <c>DELETE</c> closes it.
    /// </summary>
    public static string Voice(string subject) => $"/people/{Uri.EscapeDataString(subject)}/voice";

    /// <summary><c>POST</c>: the client says it is still there. <c>204</c>, or <c>409 voice-closed</c>.</summary>
    public static string VoiceAlive(string subject) => $"{Voice(subject)}/alive";

    /// <summary>
    /// <c>POST</c>: an utterance, as a recording (<c>audio/L16; rate=16000</c>) or as <see cref="VoiceUtterance"/> JSON; answered
    /// with <see cref="VoiceOutcome"/>.
    /// </summary>
    public static string VoiceUtterances(string subject) => $"{Voice(subject)}/utterances";

    /// <summary>The media type of a recording sent to <see cref="VoiceUtterances"/>.</summary>
    public const string VoiceAudioType = "audio/L16; rate=16000";

    /// <summary>
    /// The header of a recording that carries on an utterance: its <see cref="VoiceOutcome.UtteranceId"/>. A text utterance
    /// carries it as <see cref="VoiceUtterance.Continues"/>.
    /// </summary>
    public const string VoiceContinuesHeader = "X-Voice-Continues";

    /// <summary>
    /// The header, <c>1</c>, of a recording made while the client is muted by voice. A text utterance carries it as
    /// <see cref="VoiceUtterance.Muted"/>.
    /// </summary>
    public const string VoiceMutedHeader = "X-Voice-Muted";

    /// <summary><c>GET</c>: the harness's backend, scheduler, profiles and per-plugin usage.</summary>
    public const string Status = "/status";

    /// <summary>The jobs the assistant's models do and what fills each.</summary>
    public const string Models = "/models";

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

    /// <summary><c>GET</c> reads a conversation's history; <c>DELETE</c> takes it from the person's list, and erases it for an agent whose host says so.</summary>
    public static string Conversation(string subject, string conversationId) =>
        $"{Conversations(subject)}/{Uri.EscapeDataString(conversationId)}";

    /// <summary>
    /// <c>GET</c>: the rules a conversation offers and which it allows (<see cref="ConversationRuleList"/>); <c>POST</c>
    /// allows one or takes it back (<see cref="ConversationRulePost"/>).
    /// </summary>
    public static string ConversationRules(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/rules";

    /// <summary><c>GET</c>: how a conversation's next turn is answered (<see cref="ConversationSettings"/>).</summary>
    public static string ConversationSettings(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/settings";

    /// <summary><c>GET</c>: the commands that run in a conversation (<see cref="ShellCommandList"/>).</summary>
    public static string ConversationShell(string subject, string conversationId) =>
        $"{Conversation(subject, conversationId)}/shell";

    /// <summary>
    /// <c>GET</c>: what one of the conversation's commands printed after a point (<see cref="ShellOutputPart"/>); <c>DELETE</c>
    /// stops it.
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

    public static string PersonTurns(string subject) => $"/people/{Uri.EscapeDataString(subject)}/turns";

    /// <summary><c>GET</c>: follows one of the person's turns, replaying the frames after <paramref name="after"/>.</summary>
    public static string PersonTurnEvents(string subject, string turnId, long after = 0) =>
        $"{PersonTurns(subject)}/{Uri.EscapeDataString(turnId)}/events?after={after}";

    /// <summary><c>DELETE</c>: cancels one of the person's turns.</summary>
    public static string PersonTurnCancel(string subject, string turnId) =>
        $"{PersonTurns(subject)}/{Uri.EscapeDataString(turnId)}";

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

    /// <summary><c>POST</c>: records how a change of the conversation ended.</summary>
    public static string Confirmation(string subject, string conversationId, string handle) =>
        $"{Conversation(subject, conversationId)}/confirmations/{Uri.EscapeDataString(handle)}";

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

    /// <summary>
    /// <c>GET</c>: a person's event stream, replaying the events after <paramref name="after"/>. A reader that only watches
    /// (<paramref name="watch"/>) is not counted as a surface of the person following their turns.
    /// </summary>
    public static string PersonEvents(string subject, long after = 0, bool watch = false) =>
        $"/people/{Uri.EscapeDataString(subject)}/events?after={after}" + (watch ? "&watch=1" : "");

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
    /// The person's answers to the questions the previous turn asked (<see cref="QuestionFrame"/>). The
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

/// <summary>The names of the frames, in the SSE <c>event:</c> line and the in-band <c>type</c>.</summary>
public static class FrameTypes
{
    public const string TurnAdmitted = "turn.admitted";
    public const string TurnPreparing = "turn.preparing";
    public const string InputHeld = "input.held";
    public const string InputDelivered = "input.delivered";
    public const string TurnGated = "turn.gated";
    public const string TurnResumed = "turn.resumed";
    public const string TextDelta = "text.delta";
    public const string TextReset = "text.reset";
    public const string AudioDelta = "audio.delta";
    public const string ThinkingDelta = "thinking.delta";
    public const string ContextCompacting = "context.compacting";
    public const string StepEnded = "step.ended";
    public const string ToolStarted = "tool.started";
    public const string ToolCalled = "tool.called";
    public const string ToolProgress = "tool.progress";
    public const string ToolSuccess = "tool.success";
    public const string ToolFailed = "tool.failed";
    public const string ToolConfirmation = "tool.confirmation";
    public const string PermissionAsked = "permission.asked";
    public const string PermissionReplied = "permission.replied";
    public const string Question = "question";
    public const string MemoryOpen = "memory.open";
    public const string MemoryUsed = "memory.used";
    public const string PastFound = "past.found";

    // The turn frames of a person's event stream (GET /people/{subject}/events).
    public const string TurnStarted = "turn.started";
    public const string TurnEnded = "turn.ended";
    public const string TurnFinal = "turn.final";
    public const string TurnError = "turn.error";
    public const string Heartbeat = "heartbeat";
    public const string LogGap = "log.gap";

    // The frames of a person's event stream (GET /people/{subject}/events).
    public const string ConversationStarted = "conversation.started";
    public const string ConversationUpdated = "conversation.updated";
    public const string ConversationDeleted = "conversation.deleted";
    public const string ConversationSwitches = "conversation.switches";
    public const string ConversationRules = "conversation.rules";
    public const string MonitorsUpdated = "monitors.updated";
    public const string ShellUpdated = "shell.updated";
    public const string SubagentsUpdated = "subagents.updated";
    public const string ConfirmationPending = "confirmation.pending";
    public const string ConfirmationResolved = "confirmation.resolved";
    public const string InboxUpdated = "inbox.updated";
    public const string NoticeDue = "notice.due";
    public const string VoiceOpened = "voice.opened";
    public const string VoiceClosed = "voice.closed";
    public const string VoiceHeard = "voice.heard";

    // The frames of a picture's job, on a turn's stream when the model asked for it and on the person's event
    // stream when the person did; kept and discarded are always on the person's.
    public const string ImageQueued = "image.queued";
    public const string ImageProgress = "image.progress";
    public const string ImageReady = "image.ready";
    public const string ImageFailed = "image.failed";
    public const string ImageKept = "image.kept";
    public const string ImageDiscarded = "image.discarded";
}

/// <summary>
/// One frame of a turn's event stream. Every frame carries its <see cref="Seq"/> and a <see cref="Type"/>
/// equal to the SSE event name. A reader keys on the event name, then reads the data as the frame type
/// that name stands for.
/// </summary>
public abstract record HarnessFrame
{
    /// <summary>
    /// The frame's position in its turn, from 1, increasing by one. A reader that reattaches asks for the
    /// frames after the last <see cref="Seq"/> it saw. A heartbeat repeats the latest one.
    /// </summary>
    public long Seq { get; set; }

    /// <summary>The frame's name (<see cref="FrameTypes"/>).</summary>
    public abstract string Type { get; }
}

/// <summary><c>turn.admitted</c> — the first frame of a turn.</summary>
public sealed record TurnAdmittedFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnAdmitted;

    /// <summary>The id of the turn: what its other routes are addressed by.</summary>
    public string TurnId { get; set; } = "";

    /// <summary>
    /// The turn directly ahead of this one in its conversation, when another is running or waiting; the
    /// stream then shows this frame and nothing more until that turn ends. Absent when this one runs at once.
    /// </summary>
    public string? QueuedBehind { get; set; }

    /// <summary>The plugin's id for the conversation, so a surface that attaches to the turn knows where it belongs.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>How many turns of the conversation are ahead of this one; 0 when it runs at once.</summary>
    public int Ahead { get; set; }

    /// <summary>
    /// True on a turn nobody started (a monitor's wake), which runs unattended until it ends: its asks are
    /// evaluated against the profile's unattended set too. Absent on a turn a person started.
    /// </summary>
    public bool? Unattended { get; set; }

    /// <summary>What started the turn when it was not the person: a monitor's wake. Absent on a person's message.</summary>
    public InputSource? Source { get; set; }
}

/// <summary>
/// <c>turn.preparing</c> — the language model is being brought back, because the graphics card was lent to other work while
/// nobody used the assistant; it can take some seconds. The next frame of any other kind ends the wait. A turn that finds
/// the model there has none.
/// </summary>
public sealed record TurnPreparingFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnPreparing;
}

/// <summary>
/// <c>input.held</c> — the only frame of <c>POST /turns</c> for a message sent while a turn runs on its conversation, or
/// while reports of its sub-agents wait to be told, whose turn the message starts and then waits for: the conversation's
/// inbox holds it. A steer is delivered into <see cref="TurnId"/>, which a surface follows to see it answered; a queued
/// input waits for that turn to end and has a turn of its own, told on the person's event stream.
/// </summary>
public sealed record InputHeldFrame : HarnessFrame
{
    public override string Type => FrameTypes.InputHeld;

    /// <summary>The input's id in the inbox: what it is changed and cancelled by.</summary>
    public string InputId { get; set; } = "";

    /// <summary>One of <see cref="InputDeliveries"/>.</summary>
    public string Delivery { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>The turn running on the conversation: the one that was there, or the one that tells the reports that waited.</summary>
    public string TurnId { get; set; } = "";
}

/// <summary>
/// <c>input.delivered</c> — a message the person steered into the turn was delivered, before the turn's next model call;
/// a surface shows it as the person's message at this point of the turn.
/// </summary>
public sealed record InputDeliveredFrame : HarnessFrame
{
    public override string Type => FrameTypes.InputDelivered;

    public string InputId { get; set; } = "";

    /// <summary>What the person wrote.</summary>
    public string Text { get; set; } = "";

    /// <summary>The message id it was sent with.</summary>
    public string? MessageId { get; set; }
}

/// <summary>
/// <c>turn.gated</c> — a stop gate sent the reply back and the turn goes on: the reply written so far stands as the start
/// of the turn's reply. A surface shows it as a step of the turn's work.
/// </summary>
public sealed record TurnGatedFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnGated;

    /// <summary>The gate: <c>todo</c>, the todo list still had open items.</summary>
    public string Gate { get; set; } = "";

    /// <summary>What the gate found still open: the todo items' text.</summary>
    public IReadOnlyList<string> Open { get; set; } = [];
}

/// <summary>
/// <c>turn.resumed</c> — the turn picks up where a restart of the harness left it; the frames before it are the steps it
/// had written.
/// </summary>
public sealed record TurnResumedFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnResumed;

    /// <summary>How many of the turn's calls had answered when it picked up.</summary>
    public int After { get; set; }
}

/// <summary><c>text.delta</c> — one slice of the reply.</summary>
public sealed record TextDeltaFrame : HarnessFrame
{
    public override string Type => FrameTypes.TextDelta;
    public string Text { get; set; } = "";
}

/// <summary>
/// <c>text.reset</c> — the reply text sent so far is taken back, because the reply was rejected on review
/// and is being written again. A reader clears what it holds of the reply; the <c>text.delta</c> frames
/// that follow are the reply, and the final text holds only them.
/// </summary>
public sealed record TextResetFrame : HarnessFrame
{
    public override string Type => FrameTypes.TextReset;

    /// <summary>The check that took the reply back.</summary>
    public HistoryHook? Hook { get; set; }
}

/// <summary>
/// <c>audio.delta</c> — one spoken sentence of a turn that asked to be read aloud. The frames come in the
/// order the sentences were written, their <see cref="HarnessFrame.Seq"/> in the same log as every other
/// frame, and the last one precedes <c>turn.final</c>.
/// </summary>
public sealed record AudioDeltaFrame : HarnessFrame
{
    public override string Type => FrameTypes.AudioDelta;

    /// <summary>The media type of <see cref="Data"/> (<see cref="SpeechMimeTypes"/>).</summary>
    public string Mime { get; set; } = "";

    /// <summary>The audio, base64.</summary>
    public string Data { get; set; } = "";
}

/// <summary><c>thinking.delta</c> — one slice of the model's reasoning.</summary>
public sealed record ThinkingDeltaFrame : HarnessFrame
{
    public override string Type => FrameTypes.ThinkingDelta;
    public string Text { get; set; } = "";
}

/// <summary>
/// <c>context.compacting</c> — the context is being reduced to fit the window: <c>clearing</c> (old tool
/// outputs replaced with a placeholder) or <c>summarizing</c> (a model call, announced before it runs).
/// </summary>
public sealed record CompactingFrame : HarnessFrame
{
    public override string Type => FrameTypes.ContextCompacting;
    public string Stage { get; set; } = "";
}

/// <summary>
/// <c>step.ended</c> — one model request of the turn finished. A turn has one for every request it
/// made, ending in a tool round or in the reply; a request whose backend reported no usage has none.
/// </summary>
public sealed record StepEndedFrame : HarnessFrame
{
    public override string Type => FrameTypes.StepEnded;

    /// <summary>The request's token accounting, cached prompt tokens included when the backend reports them.</summary>
    public TurnUsage Usage { get; set; } = new();
}

/// <summary>
/// <c>tool.started</c> — the model called a tool, the harness's own or the plugin's, and the call is
/// about to run. It is what a person's surface shows of the call; it asks the plugin to run nothing (that
/// is <c>tool.called</c>, which follows it for a plugin's tool). A call refused before it ran has one too.
/// </summary>
public sealed record ToolStartedFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolStarted;

    /// <summary>Names the call, as its <c>tool.called</c> and its result do.</summary>
    public string CallId { get; set; } = "";

    public string Tool { get; set; } = "";

    /// <summary>The arguments the model sent.</summary>
    public JsonElement Arguments { get; set; }

    /// <summary>The call as a person reads it: the tool's title pattern filled from the arguments. Absent when the tool declares none.</summary>
    public string? Title { get; set; }

    /// <summary>The tool's class (<see cref="ToolClasses"/>); absent when the tool has none.</summary>
    public string? Class { get; set; }
}

/// <summary>
/// <c>tool.called</c> — the model called one of the plugin's tools. The plugin runs it as the person
/// who opened the turn and answers with <see cref="ToolResultPost"/>.
/// </summary>
public sealed record ToolCalledFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolCalled;

    /// <summary>Names the call: its answer and its progress are posted to it.</summary>
    public string CallId { get; set; } = "";

    public string Tool { get; set; } = "";

    /// <summary>The arguments the model sent, as a JSON object that satisfies the tool's schema.</summary>
    public JsonElement Arguments { get; set; }

    /// <summary>
    /// The person's answers to a question this tool asked (<see cref="ToolAsk"/>); present only on the call
    /// that delivers them. The plugin then runs the tool's answer handler, not the tool, with
    /// <see cref="Resume"/>. <see cref="Arguments"/> are those of the call that asked.
    /// </summary>
    public IReadOnlyList<QuestionAnswer>? Answers { get; set; }

    /// <summary>The <see cref="ToolAsk.Resume"/> the tool attached to the question that <see cref="Answers"/> answer.</summary>
    public JsonElement? Resume { get; set; }
}

/// <summary><c>tool.progress</c> — a running tool reported a step.</summary>
public sealed record ToolProgressFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolProgress;
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>
/// <c>tool.success</c> — a tool finished. Sent for every tool, the harness's own included.
/// <see cref="Text"/> is what the model was given; <see cref="Card"/> is the structured result a
/// surface draws, passed through untouched.
/// </summary>
public sealed record ToolSuccessFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolSuccess;
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Text { get; set; } = "";
    public JsonElement? Card { get; set; }
    public long DurationMs { get; set; }

    /// <summary>One line for a surface on what came of the call; absent when the tool wrote none.</summary>
    public string? Outcome { get; set; }

    /// <summary>Whether the conversation's own rules let the call run without asking anyone.</summary>
    public bool AllowedHere { get; set; }
}

/// <summary>
/// <c>tool.failed</c> — a tool failed, was refused, or was not answered in time. The same fields as
/// <see cref="ToolSuccessFrame"/>; <see cref="Text"/> is the error the model read.
/// </summary>
public sealed record ToolFailedFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolFailed;

    /// <summary>The hook that stopped the call, which never ran; absent on any other failure.</summary>
    public HistoryHook? Hook { get; set; }

    /// <summary>
    /// Whether the call was refused on a rule and did not fail: the person may not do it, or the harness sent it back before it
    /// ran. <see cref="Outcome"/>, when it is there, is why.
    /// </summary>
    public bool Refused { get; set; }

    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Text { get; set; } = "";
    public JsonElement? Card { get; set; }
    public long DurationMs { get; set; }

    /// <summary>One line for a surface on what came of the call; absent when the tool wrote none.</summary>
    public string? Outcome { get; set; }

    /// <summary>Whether the conversation's own rules let the call run without asking anyone.</summary>
    public bool AllowedHere { get; set; }
}

/// <summary><c>turn.final</c> — the turn ended with a reply. Terminal.</summary>
public sealed record TurnFinalFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnFinal;

    /// <summary>The whole reply. Empty when the turn ended on a tool result that set <c>terminate</c> and wrote nothing.</summary>
    public string Text { get; set; } = "";

    /// <summary>The producing call's token accounting; absent when the backend reported none.</summary>
    public TurnUsage? Usage { get; set; }

    /// <summary>The id the turn was recorded under in the conversation; 0 when it could not be recorded.</summary>
    public long RecordId { get; set; }

    /// <summary>
    /// How the turn ended, as its record's <c>outcome</c>: <c>ok</c>, <c>capHit</c> (it stopped itself: the loop guard
    /// or its step limit ended it, and the reply says why) or <c>empty</c> (the model wrote nothing).
    /// </summary>
    public string Outcome { get; set; } = "ok";

    /// <summary>
    /// The turns of past conversations the reply drew on, at most three and one for a conversation, the best first; a surface
    /// shows a card for each under the answer. The harness finds them by what the reply repeats, so the model never writes a
    /// link. Empty when the reply drew on none.
    /// </summary>
    public IReadOnlyList<PastTurn> Past { get; set; } = [];
}

/// <summary>
/// <c>turn.error</c> — the turn ended without a reply. Terminal. <see cref="Code"/> is
/// <c>assistant_failed</c> when the loop or the model failed and <c>cancelled</c> when the turn was
/// cancelled.
/// </summary>
public sealed record TurnErrorFrame : HarnessFrame
{
    public override string Type => FrameTypes.TurnError;
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";

    /// <summary>On <c>interrupted</c>, the hook that broke and stopped the turn; absent for any other cause.</summary>
    public HookBreak? Hook { get; set; }
}

/// <summary><c>heartbeat</c> — nothing happened for a while. Not part of the turn's log.</summary>
public sealed record HeartbeatFrame : HarnessFrame
{
    public override string Type => FrameTypes.Heartbeat;
}

/// <summary>
/// <c>log.gap</c> — a reattach asked for frames the bounded log no longer holds. The frames after this
/// one start at <see cref="FirstSeq"/>; this frame's own <see cref="HarnessFrame.Seq"/> is the one before it.
/// </summary>
public sealed record LogGapFrame : HarnessFrame
{
    public override string Type => FrameTypes.LogGap;

    /// <summary>The oldest frame the log still holds.</summary>
    public long FirstSeq { get; set; }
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

/// <summary>One message of a completion request.</summary>
public sealed record CompleteMessage
{
    /// <summary><c>system</c>, <c>user</c> or <c>assistant</c>.</summary>
    public string Role { get; set; } = "user";

    public string Content { get; set; } = "";
}

/// <summary>The body of <c>POST /complete</c>.</summary>
public sealed record CompleteRequest
{
    /// <summary>The profile whose prompt family serves the request.</summary>
    public string ProfileHash { get; set; } = "";

    public IReadOnlyList<CompleteMessage> Messages { get; set; } = [];

    /// <summary>
    /// The person the completion is for, when it is for one: the harness completes only for a person who holds the agent's
    /// product. Absent for the front's own needs.
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>The most tokens the reply may run to; absent leaves it unbounded.</summary>
    public int? MaxTokens { get; set; }

    /// <summary>Sampling temperature; absent uses the model's own.</summary>
    public double? Temperature { get; set; }
}

/// <summary>The answer to <c>POST /complete</c>.</summary>
public sealed record CompleteResponse
{
    public string Text { get; set; } = "";

    public TurnUsage? Usage { get; set; }
}
