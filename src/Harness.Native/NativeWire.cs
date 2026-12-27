using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Native;

// What tks_harness_call takes and gives, one request and one reply per method (docs/native-interface.md).
// A reply carries its value, or the refusal (HarnessError) in its place.

/// <summary>How the harness opens: where its state lives, the base prompts, the model's window, and any setting.</summary>
public sealed record NativeOpen
{
    public required string StateDirectory { get; init; }

    public required string PromptsDirectory { get; init; }

    public required int ContextWindow { get; init; }

    /// <summary>Settings by their configuration key, as <c>appsettings.json</c> would give them (<c>Harness:…</c>, <c>LlmAgent:…</c>).</summary>
    public Dictionary<string, string>? Settings { get; init; }

    /// <summary>
    /// The jobs the app fills itself, outside the harness (its own speech recognition and voice), as it measured them as
    /// it opened: <c>models.list</c> reports these in place of the harness's own.
    /// </summary>
    public IReadOnlyList<ModelJobStatus>? Jobs { get; init; }

    /// <summary>Whether the host's embedding model embeds pictures too: its embed function is then asked for a <c>picture</c>.</summary>
    public bool EmbedsPictures { get; init; }
}

public sealed record RegisterProfileCall(string Plugin, PluginProfile Profile);

public sealed record RegisterProfileReply(string? Hash, HarnessError? Error);

/// <summary>Opens a connection of the Agent Client Protocol for the person the opening names.</summary>
public sealed record AcpOpenCall(string Plugin, AcpOpening Opening);

public sealed record AcpOpenReply(long? Connection, HarnessError? Error);

/// <param name="Message">One message of the client's, as the protocol has it.</param>
public sealed record AcpSendCall(long Connection, string Message);

public sealed record AcpNextCall(long Connection, int WaitMs);

/// <param name="Messages">The messages for the client, in order.</param>
/// <param name="Ended">Whether nothing more will come.</param>
public sealed record AcpNextReply(IReadOnlyList<string>? Messages, bool Ended, HarnessError? Error);

public sealed record AcpCloseCall(long Connection);

public sealed record StartTurnCall(string Plugin, TurnRequest Request);

/// <summary>
/// The turn the message started, or, when its conversation's inbox holds it (<paramref name="Held"/>), the turn that takes
/// input there.
/// </summary>
public sealed record StartTurnReply(string? TurnId, HarnessError? Error, InputHeldFrame? Held = null);

public sealed record FollowCall(string Plugin, string TurnId, long After);

public sealed record FollowReply(long? Reader, HarnessError? Error);

public sealed record NextCall(long Reader, int WaitMs);

public sealed record NextReply(IReadOnlyList<TurnFrame>? Frames, bool Finished, HarnessError? Error);

public sealed record CloseCall(long Reader);

public sealed record CancelCall(string Plugin, string TurnId);

public sealed record AnswerToolCall(string Plugin, string TurnId, string CallId, ToolResultPost Result);

public sealed record ProgressCall(string Plugin, string TurnId, string CallId, string Text);

public sealed record AskCall(string Plugin, string TurnId, string CallId, PermissionAskPost Ask);

public sealed record AskReply(PermissionDecision? Decision, HarnessError? Error);

public sealed record ReplyCall(string Plugin, string Subject, string TurnId, string RequestId, PermissionReplyPost Reply);

public sealed record CompactCall(string Plugin, string Subject, string ConversationId, string ProfileHash);

public sealed record CompactReply(CompactionResult? Compaction, HarnessError? Error);

public sealed record UploadCall(string Plugin, string Subject, string? Name, byte[] Bytes);

public sealed record UploadReply(AttachmentInfo? Attachment, HarnessError? Error);

public sealed record MemoriesCall(string Plugin, string Subject);

public sealed record MemoriesReply(MemoryList? Memories, HarnessError? Error);

public sealed record WriteMemoryCall(string Plugin, string Subject, string Key, MemoryWrite Write);

public sealed record MemoryReply(MemoryEntry? Memory, HarnessError? Error);

public sealed record ForgetMemoryCall(string Plugin, string Subject, string Key);

public sealed record MemoryFileCall(string Plugin, string Subject, string Key, string FileId);

public sealed record ReadMemoryCall(string Plugin, string Subject, string Key);

/// <summary>The calls of the agent's knowledge, which belongs to no person; each mirrors a route of <c>reference/assistant-harness-protocol.md</c>.</summary>
public sealed record KnowledgeCall(string Plugin);

/// <summary><c>knowledge.browse</c>: the directories the host reads under <see cref="Path"/> (default <c>/</c>).</summary>
public sealed record KnowledgeBrowseCall(string Plugin, string? Path);

/// <summary><c>knowledge.add</c>: a directory of the host.</summary>
public sealed record KnowledgeAddCall(string Plugin, KnowledgeDirectoryAdd Add);

/// <summary><c>knowledge.removeSource</c>: an added directory; <c>knowledge.read</c>: the source again, or one file by <see cref="Path"/>.</summary>
public sealed record KnowledgeSourceCall(string Plugin, string Source, string? Path = null);

/// <summary><c>knowledge.entries</c>: a folder of a source, a page of its documents.</summary>
public sealed record KnowledgeEntriesCall(string Plugin, string Source, string? Path, int Offset = 0, int Limit = 100);

/// <summary><c>knowledge.labels</c>.</summary>
public sealed record KnowledgeLabelsCall(string Plugin, string Source, KnowledgeLabels Labels);

/// <summary><c>knowledge.describe</c>.</summary>
public sealed record KnowledgeDescribeCall(string Plugin, string Source, KnowledgeDescription Description);

/// <summary><c>knowledge.newFolder</c>.</summary>
public sealed record KnowledgePathCall(string Plugin, string? Path);

/// <summary><c>knowledge.newDocument</c> and <c>knowledge.edit</c>: a Markdown document of the agent's folder.</summary>
public sealed record KnowledgeDocumentCall(string Plugin, KnowledgeDocumentWrite Write);

/// <summary><c>knowledge.upload</c>: a file's bytes into a folder of the agent's folder.</summary>
public sealed record KnowledgeUploadCall(string Plugin, string? Folder, string Name, byte[] Bytes);

/// <summary><c>knowledge.run</c>: one bounded pass of the runner over the agent's knowledge (every agent's when none is named).</summary>
public sealed record KnowledgeRunCall(string? Plugin, int Pictures = 0);

public sealed record KnowledgeSourcesReply(KnowledgeSourceList? Sources, HarnessError? Error);

public sealed record KnowledgeBrowseReply(KnowledgeBrowse? Browse, HarnessError? Error);

public sealed record KnowledgeSourceReply(KnowledgeSource? Source, HarnessError? Error);

public sealed record KnowledgeEntriesReply(KnowledgeEntryList? Entries, HarnessError? Error);

public sealed record KnowledgeDocumentReply(KnowledgeDocument? Document, HarnessError? Error);

public sealed record KnowledgeRowReply(KnowledgeDocumentRow? Document, HarnessError? Error);

public sealed record KnowledgePassReply(int Embedded, int Described, int Waiting, HarnessError? Error);

public sealed record KnowledgeDraftsReply(KnowledgeDrafts? Drafts, HarnessError? Error);

/// <summary><c>knowledge.write</c>: a person's write of one draft.</summary>
public sealed record WriteKnowledgeCall(string Plugin, string Key, KnowledgeWrite Write);

public sealed record KnowledgeSectionReply(KnowledgeSection? Section, HarnessError? Error);

/// <summary><c>knowledge.confirm</c> (into <see cref="Folder"/> of the agent's folder) and <c>knowledge.discard</c>: one write-up of drafts.</summary>
public sealed record WriteUpCall(string Plugin, string Id, string? Folder = null);

/// <summary>What the harness asks the host of the directories it reads itself: <see cref="Op"/> is <c>directories</c>, <c>files</c> or <c>read</c>.</summary>
public sealed record NativeDirectoryRequest(string Op, string Path);

/// <summary>A directory the host reads, as <c>directories</c> lists it.</summary>
public sealed record NativeDirectoryEntry(string Name, string Path, int? Files = null);

/// <summary>A file under a directory the host reads, as <c>files</c> lists it: its path (absolute under the root), a version that changes when its bytes do, and what the host knows of it.</summary>
public sealed record NativeDirectoryFile(string Path, string Version, string Kind, long? Size = null, string? Day = null, string? Place = null, string? MimeType = null);

/// <summary>
/// The host's answer: <c>directories</c> fills <see cref="Directories"/> (and <see cref="Exists"/> false for a path that is
/// no directory it reads), <c>files</c> fills <see cref="Files"/> with every file under the root, <c>read</c> fills
/// <see cref="Bytes"/> (null when the file is gone).
/// </summary>
public sealed record NativeDirectoryAnswer(
    bool Exists = true, IReadOnlyList<NativeDirectoryEntry>? Directories = null, IReadOnlyList<NativeDirectoryFile>? Files = null, byte[]? Bytes = null);

/// <summary><c>models.list</c>: the jobs the assistant's models do and what fills each.</summary>
public sealed record ModelsReply(ModelJobList? Models, HarnessError? Error);

/// <summary>What the harness asks the host's image reader: a picture (<see cref="Bytes"/> base64 on the wire) and what to say of it.</summary>
public sealed record NativeReadRequest(string MimeType, byte[] Bytes, string Instruction);

/// <summary>The host's image reader's answer: the picture's words, or why there are none.</summary>
public sealed record NativeReadAnswer(string? Text, string? Unavailable);

/// <summary><c>memories.embed</c>: embed up to <see cref="Limit"/> of the agent's entries that wait for a vector.</summary>
public sealed record EmbedMemoriesCall(string Plugin, string Subject, int Limit = 32);

/// <summary>How many entries the round embedded, and how many still wait.</summary>
public sealed record EmbedMemoriesReply(int Embedded, int Waiting, HarnessError? Error);

/// <summary><c>past.read</c>: how the search of the person's past conversations with the agent stands.</summary>
public sealed record PastCall(string Plugin, string Subject);

/// <summary><c>past.set</c>: switch that search; off empties it.</summary>
public sealed record SetPastCall(string Plugin, string Subject, bool? On);

/// <summary>How the search stands, after the switch when it was one.</summary>
public sealed record PastReply(PastConversations? Past, HarnessError? Error);

/// <summary><c>past.index</c>: put stored turns into the search and embed up to <see cref="Limit"/> of its passages and sentences that wait for a vector.</summary>
public sealed record IndexPastCall(string Plugin, string Subject, int Limit = 32);

/// <summary>How many passages the round embedded, and how many turns and passages still wait.</summary>
public sealed record IndexPastReply(int Indexed, int Waiting, HarnessError? Error);

/// <summary>
/// What the harness asks the host's embedder: a text of a kind (<c>query</c> or <c>document</c>), already phrased as the
/// model's family words it, which the host embeds as it is; the kind says only whether a person waits for it.
/// </summary>
public sealed record NativeEmbedRequest(string Kind, string Text, string? MimeType = null, byte[]? Data = null)
{
    /// <summary>The <see cref="Kind"/> of a request to embed a picture: <see cref="MimeType"/> and <see cref="Data"/> hold it, <see cref="Text"/> is empty.</summary>
    public const string PictureKind = "picture";

    /// <summary>The <see cref="Kind"/> of a person's query, which the host answers before anything it embeds in the background.</summary>
    public const string QueryKind = "query";

    /// <summary>The <see cref="Kind"/> of a text embedded in the background.</summary>
    public const string DocumentKind = "document";
}

/// <summary>The host's embedder's answer: the vector and its model, or why there is none (no embedder ready).</summary>
public sealed record NativeEmbedAnswer(string? Model, float[]? Vector, string? Unavailable);

/// <summary>
/// What the host's files function is asked: one hidden storage call (<see cref="Tool"/>, one of <c>AgentFileTools</c>) of the
/// agent's mount as <see cref="Subject"/>, with its arguments as the JSON text of the tool's request.
/// </summary>
public sealed record NativeFilesRequest(string Plugin, string Subject, string Tool, string Arguments);

/// <summary>The host's files function's answer: the storage answer's JSON as <see cref="Text"/>, or, with <see cref="IsError"/>, the words of a refusal.</summary>
public sealed record NativeFilesAnswer(string Text, bool IsError = false);

/// <summary><c>memories.proposal</c>: the person's answer to the day a reading of the entry proposed.</summary>
public sealed record AnswerMemoryProposalCall(string Plugin, string Subject, string Key, bool Accept);

/// <summary><c>memories.sealed</c>: a private entry's text and files as its device sealed them.</summary>
public sealed record SealedMemoryCall(string Plugin, string Subject, string Key);

public sealed record SealedMemoryReply(MemorySealedContent? Sealed, HarnessError? Error);

/// <summary><c>memories.open</c>: the host's answer to a turn's <c>memory.open</c>.</summary>
public sealed record OpenMemoryCall(string Plugin, string TurnId, string CallId, MemoryOpening Opening);

/// <summary>A memory file's bytes (base64 on the wire) and media type, or why there are none.</summary>
public sealed record MemoryFileReply(string? MimeType, byte[]? Bytes, HarnessError? Error);

public sealed record PersonCall(string Plugin, string Subject);

public sealed record PersonReply(PersonProfile? Person, HarnessError? Error);

public sealed record WritePersonFactCall(string Plugin, string Subject, string Key, PersonFactWrite Write);

public sealed record PersonFactReply(PersonFact? Fact, HarnessError? Error);

public sealed record ClearPersonFactCall(string Plugin, string Subject, string Key);




public sealed record ApprovalsCall(string Plugin, string Subject);

public sealed record ApprovalsReply(PermissionList? Permissions, HarnessError? Error);

public sealed record WorkCall(string Plugin);

/// <summary><c>clock.tick</c>: one round of the monitor and notice clocks; takes nothing.</summary>
public sealed record TickCall;

/// <summary>When the next monitor or notice falls due, as of the tick; absent when none does.</summary>
public sealed record TickReply(DateTimeOffset? NextAt, HarnessError? Error);

/// <summary><c>signals.next</c>: what changed since the last call, waiting up to <paramref name="WaitMs"/> when nothing has.</summary>
public sealed record SignalsCall(int WaitMs);

public sealed record SignalsReply(IReadOnlyList<HarnessSignal>? Signals, HarnessError? Error);

/// <summary><c>notices.list</c>, and <c>notices.told</c> with a notice's id.</summary>
public sealed record NoticesCall(string Plugin, string Subject, string? NoticeId = null);

public sealed record NoticesReply(NoticeList? Notices, HarnessError? Error);

/// <summary>A person's conversation's inbox: listed, or one input changed between steer and queue or cancelled.</summary>
public sealed record InboxCall(string Plugin, string Subject, string ConversationId, string? InputId = null, string? Delivery = null);

public sealed record InboxReply(ConversationInbox? Inbox, HarnessError? Error);

public sealed record WorkReply(PluginWork? Work, HarnessError? Error)
{
    /// <summary>The monitors' polls now due: the app calls each read tool as the person and answers with <c>monitors.answer</c>.</summary>
    public IReadOnlyList<TheKrystalShip.Harness.Monitors.MonitorPoll> Polls { get; init; } = [];
}

/// <summary>
/// What the app's call of a monitor's poll returned. <c>At</c> is the time it answers as; absent, the harness's now. A
/// behaviour suite, whose clock stands still, gives the time its step of time reached.
/// </summary>
public sealed record MonitorAnswerCall(string Plugin, string MonitorId, WorkCheckPost Result, DateTimeOffset? At = null);

/// <summary>One round of the monitors as of <c>At</c>, for a behaviour suite whose clock stands still.</summary>
public sealed record MonitorRoundCall(string Plugin, DateTimeOffset At);

/// <summary>The polls a round handed out, and when the next thing falls due.</summary>
public sealed record MonitorRoundReply(IReadOnlyList<TheKrystalShip.Harness.Monitors.MonitorPoll> Polls, DateTimeOffset? NextAt, HarnessError? Error);

public sealed record RemoveApprovalCall(string Plugin, string Subject, string Id);

/// <summary><c>monitors.list</c>: a person's monitors, those of one conversation when it names one.</summary>
public sealed record MonitorsCall(string Plugin, string Subject, string? ConversationId = null);

public sealed record MonitorsReply(MonitorList? Monitors, HarnessError? Error);

/// <summary><c>monitors.stop</c>: the person stops one of their standing monitors.</summary>
public sealed record StopMonitorCall(string Plugin, string Subject, string MonitorId);

/// <summary><c>tools.switches</c>: every tool the agent's model may be offered, with its switch.</summary>
public sealed record ToolSwitchesCall(string Plugin);

/// <summary><c>tools.switch</c>: the person switches one of the agent's tools on or off.</summary>
public sealed record SwitchToolCall(string Plugin, string Subject, string Tool, bool On);

public sealed record ToolSwitchesReply(ToolSwitchList? Switches, HarnessError? Error);

/// <summary><c>hooks.list</c>: the agent's hooks.</summary>
public sealed record HooksCall(string Plugin);

/// <summary><c>hooks.set</c>: the person switches one of the agent's hooks on or off.</summary>
public sealed record SetHookCall(string Plugin, string Subject, string Name, bool On);

/// <summary><c>hooks.write</c>: the person writes a hook, or writes the one named again.</summary>
public sealed record WriteHookCall(string Plugin, string Subject, HookWrite Hook, string? Name = null);

/// <summary><c>hooks.remove</c>: the person removes a hook they wrote.</summary>
public sealed record RemoveHookCall(string Plugin, string Subject, string Name);

public sealed record HooksReply(HookList? Hooks, HarnessError? Error);

/// <summary><c>rules.list</c>: a conversation's own rules.</summary>
public sealed record ConversationRulesCall(string Plugin, string Subject, string ConversationId);

/// <summary><c>rules.set</c>: allows one of a conversation's offered rules, or takes it back.</summary>
public sealed record SetConversationRuleCall(string Plugin, string Subject, string ConversationId, ConversationRulePost Rule);

/// <summary>The answer of <c>rules.list</c> and <c>rules.set</c>.</summary>
public sealed record ConversationRulesReply(ConversationRuleList? Rules, HarnessError? Error);

public sealed record ContextCall(string Plugin, string Subject, string ConversationId);

public sealed record ContextReply(ContextBreakdown? Context, HarnessError? Error);

public sealed record WarmCall(string Plugin, string Subject, string ConversationId);

public sealed record WarmReply(ConversationWarming? Warm, HarnessError? Error);

public sealed record BranchCall(string Plugin, string Subject, string ConversationId, BranchConversationRequest Branch);

public sealed record BranchReply(ConversationInfo? Conversation, bool Created, HarnessError? Error);

public sealed record RateCall(string Plugin, string Subject, string ConversationId, long RecordId, FeedbackRequest Feedback);

public sealed record HideCall(string Plugin, string Subject, string ConversationId);

public sealed record ReadConversationCall(string Plugin, string Subject, string ConversationId);

public sealed record ReadConversationReply(ConversationHistory? Conversation, HarnessError? Error);

public sealed record ListConversationsCall(string Plugin, string Subject);

public sealed record ListConversationsReply(ConversationList? Conversations, HarnessError? Error);

/// <summary>The reply of a method that answers nothing but whether it was refused.</summary>
/// <summary><c>voice.open</c>: the person opens, or moves, their voice session.</summary>
public sealed record VoiceOpenCall(string Plugin, string Subject, VoiceOpen Open);

/// <summary><c>voice.get</c> and <c>voice.close</c>: the person's voice session.</summary>
public sealed record VoiceCall(string Plugin, string Subject);

/// <summary><c>voice.utterance</c>: what the person said, as the app's own recogniser wrote it.</summary>
public sealed record VoiceUtteranceCall(string Plugin, string Subject, VoiceUtterance Utterance);

public sealed record VoiceSessionReply(VoiceSession? Session, HarnessError? Error);

public sealed record VoiceOutcomeReply(VoiceOutcome? Outcome, HarnessError? Error);

public sealed record DoneReply(HarnessError? Error);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NativeOpen))]
[JsonSerializable(typeof(RegisterProfileCall))]
[JsonSerializable(typeof(RegisterProfileReply))]
[JsonSerializable(typeof(AcpOpenCall))]
[JsonSerializable(typeof(AcpOpenReply))]
[JsonSerializable(typeof(AcpSendCall))]
[JsonSerializable(typeof(AcpNextCall))]
[JsonSerializable(typeof(AcpNextReply))]
[JsonSerializable(typeof(AcpCloseCall))]
[JsonSerializable(typeof(StartTurnCall))]
[JsonSerializable(typeof(StartTurnReply))]
[JsonSerializable(typeof(FollowCall))]
[JsonSerializable(typeof(WorkCall))]
[JsonSerializable(typeof(TickCall))]
[JsonSerializable(typeof(TickReply))]
[JsonSerializable(typeof(SignalsCall))]
[JsonSerializable(typeof(SignalsReply))]
[JsonSerializable(typeof(NoticesCall))]
[JsonSerializable(typeof(NoticesReply))]
[JsonSerializable(typeof(InboxCall))]
[JsonSerializable(typeof(InboxReply))]
[JsonSerializable(typeof(WorkReply))]
[JsonSerializable(typeof(MonitorAnswerCall))]
[JsonSerializable(typeof(MonitorRoundCall))]
[JsonSerializable(typeof(MonitorRoundReply))]
[JsonSerializable(typeof(FollowReply))]
[JsonSerializable(typeof(NextCall))]
[JsonSerializable(typeof(NextReply))]
[JsonSerializable(typeof(CloseCall))]
[JsonSerializable(typeof(CancelCall))]
[JsonSerializable(typeof(AnswerToolCall))]
[JsonSerializable(typeof(ProgressCall))]
[JsonSerializable(typeof(AskCall))]
[JsonSerializable(typeof(AskReply))]
[JsonSerializable(typeof(ReplyCall))]
[JsonSerializable(typeof(CompactCall))]
[JsonSerializable(typeof(CompactReply))]
[JsonSerializable(typeof(UploadCall))]
[JsonSerializable(typeof(UploadReply))]
[JsonSerializable(typeof(MemoriesCall))]
[JsonSerializable(typeof(MemoriesReply))]
[JsonSerializable(typeof(WriteMemoryCall))]
[JsonSerializable(typeof(MemoryReply))]
[JsonSerializable(typeof(ForgetMemoryCall))]
[JsonSerializable(typeof(MemoryFileCall))]
[JsonSerializable(typeof(ReadMemoryCall))]
[JsonSerializable(typeof(AnswerMemoryProposalCall))]
[JsonSerializable(typeof(KnowledgeCall))]
[JsonSerializable(typeof(KnowledgeBrowseCall))]
[JsonSerializable(typeof(KnowledgeAddCall))]
[JsonSerializable(typeof(KnowledgeSourceCall))]
[JsonSerializable(typeof(KnowledgeEntriesCall))]
[JsonSerializable(typeof(KnowledgeLabelsCall))]
[JsonSerializable(typeof(KnowledgeDescribeCall))]
[JsonSerializable(typeof(KnowledgePathCall))]
[JsonSerializable(typeof(KnowledgeDocumentCall))]
[JsonSerializable(typeof(KnowledgeUploadCall))]
[JsonSerializable(typeof(KnowledgeRunCall))]
[JsonSerializable(typeof(KnowledgeSourcesReply))]
[JsonSerializable(typeof(KnowledgeBrowseReply))]
[JsonSerializable(typeof(KnowledgeSourceReply))]
[JsonSerializable(typeof(KnowledgeEntriesReply))]
[JsonSerializable(typeof(KnowledgeDocumentReply))]
[JsonSerializable(typeof(KnowledgeRowReply))]
[JsonSerializable(typeof(KnowledgePassReply))]
[JsonSerializable(typeof(KnowledgeDraftsReply))]
[JsonSerializable(typeof(WriteKnowledgeCall))]
[JsonSerializable(typeof(KnowledgeSectionReply))]
[JsonSerializable(typeof(WriteUpCall))]
[JsonSerializable(typeof(NativeDirectoryRequest))]
[JsonSerializable(typeof(NativeDirectoryAnswer))]
[JsonSerializable(typeof(ModelsReply))]
[JsonSerializable(typeof(NativeFilesRequest))]
[JsonSerializable(typeof(NativeFilesAnswer))]
[JsonSerializable(typeof(EmbedMemoriesCall))]
[JsonSerializable(typeof(EmbedMemoriesReply))]
[JsonSerializable(typeof(PastCall))]
[JsonSerializable(typeof(SetPastCall))]
[JsonSerializable(typeof(PastReply))]
[JsonSerializable(typeof(IndexPastCall))]
[JsonSerializable(typeof(IndexPastReply))]
[JsonSerializable(typeof(NativeEmbedRequest))]
[JsonSerializable(typeof(NativeReadRequest))]
[JsonSerializable(typeof(NativeReadAnswer))]
[JsonSerializable(typeof(NativeEmbedAnswer))]
[JsonSerializable(typeof(MemoryFileReply))]
[JsonSerializable(typeof(SealedMemoryCall))]
[JsonSerializable(typeof(SealedMemoryReply))]
[JsonSerializable(typeof(OpenMemoryCall))]
[JsonSerializable(typeof(PersonCall))]
[JsonSerializable(typeof(PersonReply))]
[JsonSerializable(typeof(WritePersonFactCall))]
[JsonSerializable(typeof(PersonFactReply))]
[JsonSerializable(typeof(ClearPersonFactCall))]
[JsonSerializable(typeof(ApprovalsCall))]
[JsonSerializable(typeof(ApprovalsReply))]
[JsonSerializable(typeof(RemoveApprovalCall))]
[JsonSerializable(typeof(MonitorsCall))]
[JsonSerializable(typeof(MonitorsReply))]
[JsonSerializable(typeof(StopMonitorCall))]
[JsonSerializable(typeof(ToolSwitchesCall))]
[JsonSerializable(typeof(SwitchToolCall))]
[JsonSerializable(typeof(ToolSwitchesReply))]
[JsonSerializable(typeof(HooksCall))]
[JsonSerializable(typeof(SetHookCall))]
[JsonSerializable(typeof(WriteHookCall))]
[JsonSerializable(typeof(RemoveHookCall))]
[JsonSerializable(typeof(HooksReply))]
[JsonSerializable(typeof(ConversationRulesCall))]
[JsonSerializable(typeof(SetConversationRuleCall))]
[JsonSerializable(typeof(ConversationRulesReply))]
[JsonSerializable(typeof(ContextCall))]
[JsonSerializable(typeof(ContextReply))]
[JsonSerializable(typeof(WarmCall))]
[JsonSerializable(typeof(WarmReply))]
[JsonSerializable(typeof(BranchCall))]
[JsonSerializable(typeof(BranchReply))]
[JsonSerializable(typeof(RateCall))]
[JsonSerializable(typeof(HideCall))]
[JsonSerializable(typeof(ReadConversationCall))]
[JsonSerializable(typeof(ReadConversationReply))]
[JsonSerializable(typeof(ListConversationsCall))]
[JsonSerializable(typeof(ListConversationsReply))]
[JsonSerializable(typeof(VoiceOpenCall))]
[JsonSerializable(typeof(VoiceCall))]
[JsonSerializable(typeof(VoiceUtteranceCall))]
[JsonSerializable(typeof(VoiceSessionReply))]
[JsonSerializable(typeof(VoiceOutcomeReply))]
[JsonSerializable(typeof(DoneReply))]
internal sealed partial class NativeJsonContext : JsonSerializerContext;
