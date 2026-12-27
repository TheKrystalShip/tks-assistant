using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

// The routes the front relays to its people: conversations, memory and commands, each addressed by the
// person's tks-auth subject, plus the harness's status. They follow the compatibility rule of
// PluginProfile. docs/harness-protocol.md is the prose of this contract.

/// <summary>One conversation of a person under the calling agent, as a history list shows it.</summary>
public sealed record ConversationInfo
{
    /// <summary>The agent's own id for the conversation: what its turns name as <c>conversationId</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>What the conversation is called: its first prompt, shortened, or <c>New chat</c> while it holds no turn.</summary>
    public string Title { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }

    /// <summary>The completed turns in the conversation.</summary>
    public int TurnCount { get; set; }

    /// <summary>Whether the conversation's next turn reasons first, unless the turn says otherwise.</summary>
    public bool Think { get; set; }

    /// <summary>The conversation this one was branched from; absent on a conversation that is not a branch.</summary>
    public BranchOrigin? BranchedFrom { get; set; }

    /// <summary>
    /// Whether the person hid the conversation. A listing that leaves hidden conversations out never sets it; the
    /// native listing that includes them does, so a surface can take a hidden conversation off its own list.
    /// </summary>
    public bool Hidden { get; set; }

    /// <summary>
    /// What the conversation is when it is a sub-agent of another: its parent, its state now and its description, which is
    /// also its <see cref="Title"/>. A surface nests it under <see cref="SubagentInfo.ParentId"/>. Absent on a conversation
    /// that is not a sub-agent. Its <see cref="SubagentInfo.Prompt"/> is left out; the history carries it.
    /// </summary>
    public SubagentInfo? Subagent { get; set; }

    /// <summary>How many of this conversation's sub-agents are working or waiting on the person; 0 when it has none.</summary>
    public int SubagentsWorking { get; set; }

    /// <summary>Whether one of this conversation's sub-agents has an ask waiting on the person, which marks the row.</summary>
    public bool SubagentAsking { get; set; }
}

/// <summary>
/// The conversation a branch was made from and the last turn it keeps (its cut). The parent's
/// <see cref="ConversationId"/> and <see cref="Title"/> are empty when the parent is deleted, and
/// <see cref="Deleted"/> says so.
/// </summary>
public sealed record BranchOrigin
{
    public string ConversationId { get; set; } = "";

    public string Title { get; set; } = "";

    public bool Deleted { get; set; }

    /// <summary>The <c>recordId</c> of the last turn the branch keeps; absent when it keeps none (a branch of the first message).</summary>
    public long? ThroughRecordId { get; set; }
}

/// <summary>One branch of a conversation, as the conversation lists its own.</summary>
public sealed record BranchLink
{
    public string ConversationId { get; set; } = "";

    /// <summary>The branch's own title: its first message.</summary>
    public string Title { get; set; } = "";

    /// <summary>The <c>recordId</c> of the last turn of this conversation the branch keeps; absent when it keeps none.</summary>
    public long? ThroughRecordId { get; set; }
}

/// <summary>The body of the request that branches a conversation.</summary>
public sealed record BranchConversationRequest
{
    /// <summary>
    /// The id the caller wants for the branch. Absent lets the harness mint one. An id that already is this
    /// branch, cut at the same turn, is answered with that conversation unchanged.
    /// </summary>
    public string? ConversationId { get; set; }

    /// <summary>
    /// The <c>recordId</c> of the last turn the branch keeps: one the conversation holds, its own or
    /// inherited. Absent keeps nothing.
    /// </summary>
    public long? ThroughRecordId { get; set; }
}

/// <summary>The answer to listing a person's conversations, most recently active first.</summary>
public sealed record ConversationList
{
    public IReadOnlyList<ConversationInfo> Conversations { get; set; } = [];
}

/// <summary>The body of the request that starts a conversation.</summary>
public sealed record StartConversationRequest
{
    /// <summary>
    /// The id the caller wants for the conversation. Absent lets the harness mint one. An id the person
    /// already has is answered with that conversation unchanged.
    /// </summary>
    public string? ConversationId { get; set; }
}

/// <summary>One conversation's history: every turn and compaction checkpoint, oldest first.</summary>
public sealed record ConversationHistory
{
    public string Id { get; set; } = "";

    public IReadOnlyList<HistoryEntry> Entries { get; set; } = [];

    /// <summary>Whether the next turn reasons first, unless the turn says otherwise.</summary>
    public bool Think { get; set; }

    /// <summary>The conversation this one was branched from; absent on a conversation that is not a branch.</summary>
    public BranchOrigin? BranchedFrom { get; set; }

    /// <summary>This conversation's own branches that are not deleted and hold a turn of their own, oldest first.</summary>
    public IReadOnlyList<BranchLink> Branches { get; set; } = [];

    /// <summary>
    /// What this conversation is when it is a sub-agent of another: its parent's id and title, the prompt it was given,
    /// its state and when it last reported. Absent on a conversation that is not a sub-agent.
    /// </summary>
    public SubagentInfo? Subagent { get; set; }

    /// <summary>The sub-agents this conversation started, oldest first, as they stand now.</summary>
    public IReadOnlyList<SubagentInfo> Subagents { get; set; } = [];
}

/// <summary>How a conversation's next turn is answered, unless the turn says otherwise.</summary>
public sealed record ConversationSettings
{
    /// <summary>Whether it reasons first.</summary>
    public bool Think { get; set; }

    /// <summary>The language model that answers it.</summary>
    public ConversationModel Model { get; set; } = new();

    /// <summary>The mode it is in, one of <see cref="Modes"/>; absent for an agent that offers none.</summary>
    public string? Mode { get; set; }

    /// <summary>The modes it can be set to, in the agent's order; empty for an agent that offers none.</summary>
    public IReadOnlyList<ConversationModeChoice> Modes { get; set; } = [];
}

/// <summary>A mode a conversation can be set to.</summary>
/// <param name="Id">One of <see cref="ConversationModes"/>.</param>
/// <param name="Name">What people call it, such as <c>Plan only</c>.</param>
public sealed record ConversationModeChoice(string Id, string Name);

/// <summary>A language model as a conversation names it.</summary>
public sealed record ConversationModel
{
    /// <summary>The model's id, as the harness names it to its server.</summary>
    public string Id { get; set; } = "";

    /// <summary>What people call it, such as <c>Gemma 4 12B</c>; its id where the harness knows no other name.</summary>
    public string Name { get; set; } = "";
}

/// <summary>The kinds of <see cref="HistoryEntry.Kind"/>.</summary>
public static class HistoryEntryKinds
{
    public const string Turn = "turn";

    public const string Checkpoint = "checkpoint";

    /// <summary>What a memory review of the conversation remembered or forgot; one that wrote nothing leaves no entry.</summary>
    public const string Review = "review";

    /// <summary>A change of the conversation's own rules: a permission it allowed here, or took back.</summary>
    public const string Rule = "rule";
}

/// <summary>An entry of a conversation's history: a turn, a checkpoint a compaction wrote, a notice, a memory review, or a change of its rules.</summary>
public sealed record HistoryEntry
{
    /// <summary><c>turn</c>, <c>checkpoint</c>, <c>notice</c>, <c>review</c> or <c>rule</c> (<see cref="HistoryEntryKinds"/>).</summary>
    public string Kind { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the turn began; absent on a checkpoint.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>
    /// The id the entry is recorded under: the <c>recordId</c> of the turn's <c>turn.final</c> frame, and
    /// what feedback names. 0 on a checkpoint and on a turn whose outcome is <c>unfinished</c>.
    /// </summary>
    public long RecordId { get; set; }

    /// <summary>
    /// The conversation that holds the record, on an entry a branch inherits; absent on the conversation's
    /// own entries. Feedback and decisions on the entry are addressed to it.
    /// </summary>
    public string? ConversationId { get; set; }

    public HistoryTurn? Turn { get; set; }

    /// <summary>
    /// Whether the turn is the first after a rewind that took back turns and differs, in its words or its files, from the
    /// first turn it took back (the message it replaces); a turn that sends that message again unchanged is a retry and is not
    /// marked. Absent when false.
    /// </summary>
    public bool? Edited { get; set; }

    /// <summary>The compaction summary, on a checkpoint.</summary>
    public string? CheckpointSummary { get; set; }

    /// <summary>What the review remembered and forgot, on a review.</summary>
    public HistoryReview? Review { get; set; }

    /// <summary>The rule that changed, on a rule entry; <see cref="CreatedAt"/> is when.</summary>
    public HistoryRule? Rule { get; set; }

    public HistoryFeedback? Feedback { get; set; }
}

/// <summary>One change of a conversation's own rules, as the history places it among the turns.</summary>
public sealed record HistoryRule
{
    /// <summary>The permission, or <see cref="ConversationRules.EveryAsk"/>.</summary>
    public string Permission { get; set; } = "";

    /// <summary>How a person reads it, the title it was offered under; empty for <see cref="ConversationRules.EveryAsk"/>.</summary>
    public string Title { get; set; } = "";

    /// <summary>True when the conversation allowed it, false when it took the permission back.</summary>
    public bool Allowed { get; set; }
}

/// <summary>
/// One turn as recorded: a completed one, or one that has steps and no end (outcome <c>unfinished</c>), which
/// holds its prompt and the calls with the results it has and no reply.
/// </summary>
public sealed record HistoryTurn
{
    public string Prompt { get; set; } = "";

    /// <summary>The files the person attached to <see cref="Prompt"/>, in the order they attached them.</summary>
    public IReadOnlyList<AttachmentInfo> Attachments { get; set; } = [];

    public string? Final { get; set; }

    public bool Think { get; set; }

    public string? Thinking { get; set; }

    /// <summary>The tool calls in the order they were made.</summary>
    public IReadOnlyList<HistoryTool> Tools { get; set; } = [];

    /// <summary>
    /// The saved entries the harness put beside <see cref="Prompt"/> for the model to answer from, best match first, as the
    /// turn's <c>memory.used</c> frame carried them. Empty when none bore on the message.
    /// </summary>
    public IReadOnlyList<MemoryUse> Memories { get; set; } = [];

    /// <summary>
    /// The turns of past conversations the harness put beside <see cref="Prompt"/>, as the turn's <c>past.found</c> frame
    /// carried them, each as its conversation stands now. Empty when it put none.
    /// </summary>
    public IReadOnlyList<PastTurn> PastFound { get; set; } = [];

    /// <summary>
    /// The turns of past conversations the reply drew on, as <c>turn.final</c> carried them, each as its
    /// conversation stands now: a deleted one says so. Empty when it drew on none.
    /// </summary>
    public IReadOnlyList<PastTurn> Past { get; set; } = [];

    /// <summary>The producing call's token accounting; absent when the backend reported none.</summary>
    public TurnUsage? Usage { get; set; }

    /// <summary>
    /// <c>ok</c>, <c>error</c>, <c>capHit</c>, <c>cancelled</c>, <c>empty</c>, <c>interrupted</c> (cut off after it
    /// wrote steps, and ended when the next message arrived) or <c>unfinished</c> (steps and no end yet, so no
    /// <c>final</c>).
    /// </summary>
    public string Outcome { get; set; } = "";

    /// <summary>The turn this one continues, by its key; absent on a turn that is not a continuation.</summary>
    public string? Continues { get; set; }

    /// <summary>
    /// The message id the turn was started with, as its request named it. A resumed turn carries the id of the
    /// request that started it; absent on a turn no request started.
    /// </summary>
    public string? MessageId { get; set; }

    /// <summary>
    /// The messages the person steered into the turn while it ran, in the order delivered; a surface shows each as the
    /// person's message after the first <see cref="HistorySteer.After"/> of <see cref="Tools"/>. Empty when it took none.
    /// </summary>
    public IReadOnlyList<HistorySteer> Steers { get; set; } = [];

    /// <summary>
    /// The times a stop gate sent the reply back, in order; a surface shows each as a step of the turn after the first
    /// <see cref="HistoryGate.After"/> of <see cref="Tools"/>. Empty when none did.
    /// </summary>
    public IReadOnlyList<HistoryGate> Gates { get; set; } = [];

    /// <summary>What the turn's hooks answered, in order. Empty when none had anything to say.</summary>
    public IReadOnlyList<HistoryHook> Hooks { get; set; } = [];

    /// <summary>When the turn picked up after a restart of the harness, in order. Empty when it ran through.</summary>
    public IReadOnlyList<HistoryResume> Resumes { get; set; } = [];

    /// <summary>True on a turn nobody started, which ran unattended; absent on a turn a person started.</summary>
    public bool? Unattended { get; set; }

    /// <summary>What started the turn when it was not the person: a monitor's wake.</summary>
    public InputSource? Source { get; set; }

    /// <summary>True on an unattended turn whose whole reply was <c>[SILENT]</c>, which a surface folds into one quiet line.</summary>
    public bool? Silent { get; set; }
}

/// <summary>A stop gate that sent a recorded turn's reply back.</summary>
public sealed record HistoryGate
{
    /// <summary>The gate: <c>todo</c>.</summary>
    public string Gate { get; set; } = "";

    /// <summary>What it found still open: the todo items' text.</summary>
    public IReadOnlyList<string> Open { get; set; } = [];

    /// <summary>How many of the turn's calls had answered then.</summary>
    public int After { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>A recorded turn picking up after a restart of the harness.</summary>
public sealed record HistoryResume
{
    /// <summary>How many of the turn's calls had answered when it picked up.</summary>
    public int After { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>A message the person steered into a recorded turn.</summary>
public sealed record HistorySteer
{
    public string Text { get; set; } = "";

    public string? MessageId { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>How many of the turn's calls had answered when it was delivered.</summary>
    public int After { get; set; }

    /// <summary>
    /// Set when it was delivered while the reply was written: how many characters of the turn's reply stood before it. A
    /// surface shows it between that part of the reply and the rest, which answers it.
    /// </summary>
    public int? ReplyAt { get; set; }
}

/// <summary>One tool call of a recorded turn, with the field names of the live tool frames.</summary>
public sealed record HistoryTool
{
    /// <summary>The hook that stopped the call, which never ran; absent on every other call.</summary>
    public HistoryHook? Hook { get; set; }

    public string Tool { get; set; } = "";

    /// <summary>The call's id, as its frames carried it; absent on a call recorded without one.</summary>
    public string? CallId { get; set; }

    public JsonElement Arguments { get; set; }

    /// <summary>The call as a person reads it, as its <c>tool.started</c> carried it; absent when the tool declares no title.</summary>
    public string? Title { get; set; }

    /// <summary>The tool's class; absent on a call recorded without one.</summary>
    public string? Class { get; set; }

    /// <summary>What the model read.</summary>
    public string Summary { get; set; } = "";

    /// <summary>The tool's line on what came of the call; absent when it wrote none.</summary>
    public string? Outcome { get; set; }

    /// <summary>The structured result the agent's server sent for a surface, untouched.</summary>
    public JsonElement? Card { get; set; }

    public bool IsError { get; set; }

    /// <summary>Whether the call was refused on a rule and did not fail, as its <c>tool.failed</c> said.</summary>
    public bool Refused { get; set; }

    public long DurationMs { get; set; }

    /// <summary>The change the call made, with how it ended once it has; absent on a call that made none.</summary>
    public PendingConfirmation? Confirmation { get; set; }

    /// <summary>What the call asked the person and how they answered; absent on a call that asked nobody.</summary>
    public PermissionOutcome? Permission { get; set; }

    /// <summary>
    /// The questions an MCP tool put to the person in place of a result, as the question card shows them, so a reloaded
    /// conversation draws the card again; absent on a call that put none.
    /// </summary>
    public IReadOnlyList<AskedQuestion>? Questions { get; set; }
}

/// <summary>A person's verdict on one recorded turn.</summary>
public sealed record HistoryFeedback
{
    /// <summary><c>up</c> or <c>down</c>.</summary>
    public string Rating { get; set; } = "";

    public string? Note { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>The body of the request that rates a turn.</summary>
public sealed record FeedbackRequest
{
    /// <summary><c>up</c>, <c>down</c>, or absent to withdraw a verdict already left.</summary>
    public string? Rating { get; set; }

    /// <summary>What went wrong; kept on <c>down</c> only.</summary>
    public string? Note { get; set; }
}

/// <summary>The body of the request that compacts a conversation.</summary>
public sealed record CompactRequest
{
    /// <summary>
    /// The profile the conversation's turns run under; blank is the agent's current one. The summary is written on
    /// that profile's slot, so the only cached prompt it can disturb is the conversation's own.
    /// </summary>
    public string ProfileHash { get; set; } = "";
}

/// <summary>What compacting a conversation did.</summary>
public sealed record CompactionResult
{
    /// <summary>False when there was too little history to be worth a model call; the history is untouched.</summary>
    public bool Compacted { get; set; }

    public int MessagesCompacted { get; set; }

    public string Summary { get; set; } = "";
}

/// <summary>
/// Where a memory line came from: the message of the person, or the tool result, that shows what it says. A surface draws it
/// as "From your message at 8:04 PM" or "From the result of <see cref="Title"/> at 8:04 PM".
/// </summary>
public sealed record MemorySourceInfo
{
    /// <summary><c>message</c> or <c>result</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>When the message was sent, or the result was written.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>The conversation history entry (<see cref="HistoryEntry.RecordId"/>) that holds it; absent when it is the turn still running.</summary>
    public long? RecordId { get; set; }

    /// <summary>The id the message was sent with, when it had one.</summary>
    public string? MessageId { get; set; }

    /// <summary>The title of the call a result is of (its tool's title, or its name); absent on a message.</summary>
    public string? Title { get; set; }
}

/// <summary>One memory line a review wrote or removed, with where it came from.</summary>
public sealed record ReviewedLine
{
    /// <summary>The memory's key, as <see cref="MemoryEntry.Key"/> names it, so the line can be forgotten by it.</summary>
    public string Key { get; set; } = "";

    public string Text { get; set; } = "";

    /// <summary>The message or result that showed the line, or showed it was wrong; absent when none is recorded.</summary>
    public MemorySourceInfo? From { get; set; }
}

/// <summary>What one memory review of a conversation did; at least one of the lists holds a line.</summary>
public sealed record HistoryReview
{
    public IReadOnlyList<ReviewedLine> Remembered { get; set; } = [];

    public IReadOnlyList<ReviewedLine> Forgotten { get; set; } = [];
}

/// <summary>One thing the assistant remembers about a person: a line it saved, or what the person wrote or shared.</summary>
public sealed record MemoryEntry
{
    /// <summary>The slug the memory is filed under: lowercase letters, digits and single hyphens.</summary>
    public string Key { get; set; } = "";

    /// <summary>The entry's one line: what the memory block shows when the entry is <see cref="Always"/>, and what a search lists.</summary>
    public string Summary { get; set; } = "";

    /// <summary>The whole of what was kept, read on demand through <c>recall</c>; empty when the summary said everything.</summary>
    public string Body { get; set; } = "";

    /// <summary>The last day the entry holds, <c>yyyy-MM-dd</c>; absent when it holds until it is forgotten.</summary>
    public string? Until { get; set; }

    /// <summary>Whether <see cref="Until"/> has passed in UTC. An expired entry is kept, leaves the memory block, and reads as expired.</summary>
    public bool Expired { get; set; }

    /// <summary>Whether every turn reads it in the memory block; otherwise <c>recall</c> finds it when a request needs it.</summary>
    public bool Always { get; set; } = true;

    /// <summary>The files kept with the entry, each read by its id; empty when it has none.</summary>
    public IReadOnlyList<MemoryFileInfo> Files { get; set; } = [];

    /// <summary>
    /// Whether the entry's pictures are read: their text transcribed into the body and the summary saying what they are.
    /// True for an entry with no pictures; false until a reading (<c>POST .../memories/{key}/read</c>) has run.
    /// </summary>
    public bool Read { get; set; } = true;

    /// <summary>
    /// The day a reading of the entry's pictures found something happens on, <c>yyyy-MM-dd</c>, proposed as the entry's
    /// <see cref="Until"/> with a reminder the day before; absent when nothing is proposed. It stands until the person
    /// answers it (<c>POST .../memories/{key}/proposal</c>).
    /// </summary>
    public string? ProposedDay { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    /// <summary>
    /// <c>person</c> for one the person wrote or kept (through the memory routes), <c>conversation</c> for one the assistant
    /// saved.
    /// </summary>
    public string Source { get; set; } = "";

    /// <summary>The agent that wrote it.</summary>
    public string Plugin { get; set; } = "";

    /// <summary>The message or result it came from; absent on one written by hand or before lines named their source.</summary>
    public MemorySourceInfo? From { get; set; }
    /// <summary>
    /// The conversation it was saved or kept from, by the id the surface opens it with; absent on one written by hand.
    /// </summary>
    public string? Conversation { get; set; }

    /// <summary>
    /// True when the harness does not know every turn the entry came from, so that a past conversation may still hold what it
    /// says after it is forgotten: a surface says so before the person confirms. Absent otherwise.
    /// </summary>
    public bool? PastMayHold { get; set; }

    /// <summary>
    /// Whether the entry's text and files are sealed by the device that wrote it. A private entry's <see cref="Body"/> is
    /// empty and its files' bytes are sealed; only its summary is in clear, and <c>recall</c> opens it only through its
    /// host (<c>memory.open</c>).
    /// </summary>
    public bool Private { get; set; }
}

/// <summary>A person's memories under one agent, most recently written first.</summary>
public sealed record MemoryList
{
    public IReadOnlyList<MemoryEntry> Memories { get; set; } = [];
}

/// <summary>The body of the request that writes a memory. The key is the route's.</summary>
public sealed record MemoryWrite
{
    /// <summary>Required: the entry's one line.</summary>
    public string? Summary { get; set; }

    /// <summary>The whole of what is kept, of any length; absent means none.</summary>
    public string? Body { get; set; }

    /// <summary>The last day the entry holds, <c>yyyy-MM-dd</c>; absent means it holds until it is forgotten.</summary>
    public string? Until { get; set; }

    /// <summary>Whether every turn reads it in the memory block; absent means it does. What a person shares is not.</summary>
    public bool? Always { get; set; }

    /// <summary>
    /// The files to keep with the entry, in place of any it had: ids of uploaded attachments
    /// (<c>POST /people/{subject}/attachments</c>), and ids of the entry's own files to keep as they are. Absent keeps the
    /// files it has, and an empty list removes them.
    /// </summary>
    public IReadOnlyList<string>? Attachments { get; set; }

    /// <summary>
    /// Where in a conversation the person kept this from, with Remember on a message, an answer, a selection of one or a
    /// picture; absent on one written by hand, and on a write that corrects an entry, which keeps where it came from.
    /// </summary>
    public MemoryShare? From { get; set; }
    /// <summary>
    /// True writes a private entry, whose text and files the device seals before they reach the harness: they come in
    /// <c>sealedBody</c> and <c>sealedFiles</c>, and <c>body</c> and <c>attachments</c> stay absent. Only a harness whose host seals keeps one; elsewhere the write is refused. Absent or false writes an entry
    /// in clear, which opens a private one: its sealed text and files give way to what the write gives.
    /// </summary>
    public bool? Private { get; set; }

    /// <summary>
    /// A private entry's text as its device sealed it (base64); absent keeps the sealed text a private entry has, and an
    /// entry written private from clear then has none.
    /// </summary>
    public byte[]? SealedBody { get; set; }

    /// <summary>
    /// A private entry's files as its device sealed them, in place of any it had; absent keeps the sealed files a private
    /// entry has, and an empty list removes them.
    /// </summary>
    public IReadOnlyList<MemorySealedFile>? SealedFiles { get; set; }
}

/// <summary>Where in a conversation a person kept an entry from (<see cref="MemoryWrite.From"/>).</summary>
public sealed record MemoryShare
{
    /// <summary>The conversation's id, one of the person's own.</summary>
    public string Conversation { get; set; } = "";
    /// <summary>
    /// The history entry (<see cref="HistoryEntry.RecordId"/>) of the turn whose message or answer it is; absent while that
    /// turn is still running.
    /// </summary>
    public long? RecordId { get; set; }
    /// <summary><c>message</c> for the person's message or a picture it carried, <c>answer</c> for the assistant's answer.</summary>
    public string Kind { get; set; } = "";
}

/// <summary>
/// The body of <c>POST /people/{subject}/memories/{key}/proposal</c>: the person's answer to the day a reading proposed
/// (<see cref="MemoryEntry.ProposedDay"/>).
/// </summary>
public sealed record MemoryProposalAnswer
{
    /// <summary>
    /// True keeps the entry until the day and makes a reminder of it the day before; false leaves the entry as it is. Either
    /// way the proposal is answered and stands no more.
    /// </summary>
    public bool Accept { get; set; }

    /// <summary>
    /// The day to keep it until when accepting, <c>yyyy-MM-dd</c>, in place of the one proposed: the person chose another.
    /// Absent keeps the proposed day; today or a day ahead.
    /// </summary>
    public string? Day { get; set; }
}

/// <summary>One file of a private entry, sealed by the device that writes it.</summary>
public sealed record MemorySealedFile
{
    /// <summary>The file's name, as the person's device gave it.</summary>
    public string Name { get; set; } = "";

    /// <summary>The media type of the file before it was sealed.</summary>
    public string MimeType { get; set; } = "";

    /// <summary><c>image</c>, <c>text</c> or <c>document</c>, as the file was before it was sealed.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The sealed bytes (base64).</summary>
    public byte[] Bytes { get; set; } = [];
}

/// <summary>
/// <c>memory.open</c>: <c>recall</c> asks the host to open a private entry for the running turn. The host answers it in
/// process with <c>memories.open</c> (<see cref="MemoryOpening"/>), and the call waits until it does or the turn ends.
/// </summary>
public sealed record MemoryOpenFrame : HarnessFrame
{
    public override string Type => FrameTypes.MemoryOpen;

    /// <summary>The <c>recall</c> call that asks; the answer names it.</summary>
    public string CallId { get; set; } = "";

    /// <summary>The entry's key, by which the host reads its sealed bytes (<c>memories.sealed</c>).</summary>
    public string Key { get; set; } = "";

    /// <summary>The entry's summary, in clear, for the host to say what is being opened.</summary>
    public string Summary { get; set; } = "";
}

/// <summary>
/// <c>memory.used</c>: the saved entries the harness put beside the person's message for the model to answer from, found by
/// their words or by meaning (the turn's reminder). Sent once, before the answer, on a turn whose message any entry bears on;
/// a surface shows them as a step of the turn ("Used your memory"), and the history keeps them (<see cref="HistoryTurn.Memories"/>).
/// </summary>
public sealed record MemoryUsedFrame : HarnessFrame
{
    public override string Type => FrameTypes.MemoryUsed;

    /// <summary>The entries, best match first.</summary>
    public IReadOnlyList<MemoryUse> Entries { get; set; } = [];
}

/// <summary>One saved entry put beside a message, and how it was found.</summary>
public sealed record MemoryUse
{
    /// <summary>The entry's key, which opens it.</summary>
    public string Key { get; set; } = "";

    /// <summary>The entry's one line, as it stood when it was found.</summary>
    public string Summary { get; set; } = "";

    /// <summary>How it was found: one of <see cref="MemoryMatchKinds"/>.</summary>
    public string Match { get; set; } = "";

    /// <summary>True on a section of the agent's knowledge (<c>kn-</c> keys), which is no one person's; absent on a saved entry.</summary>
    public bool? Knowledge { get; set; }
}

/// <summary>How an entry beside a message was found.</summary>
public static class MemoryMatchKinds
{
    /// <summary>By the words of the message, in the entry's full text.</summary>
    public const string Words = "words";

    /// <summary>By meaning, its vector near the message's.</summary>
    public const string Meaning = "meaning";

    /// <summary>By both.</summary>
    public const string Both = "both";

    /// <summary>A section of the agent's knowledge placed because a document found by meaning links to its document.</summary>
    public const string Link = "link";
}

/// <summary>Why a host left a private entry closed.</summary>
public static class MemoryOpenRefusals
{
    /// <summary>The person was asked and refused, or cancelled.</summary>
    public const string Declined = "declined";

    /// <summary>Nobody could be asked: nothing of the host is on screen.</summary>
    public const string Away = "away";

    public static readonly IReadOnlyList<string> All = [Declined, Away];
}

/// <summary>
/// The host's answer to a <see cref="MemoryOpenFrame"/>: the entry's text and pictures in clear for that one turn, or why
/// it stays closed. What is opened is shown in the <c>recall</c> result and never written back to the memory.
/// </summary>
public sealed record MemoryOpening
{
    /// <summary>The entry's text in clear; present when it was opened, empty when it holds none.</summary>
    public string? Body { get; set; }

    /// <summary>The entry's pictures in clear, each by its file's id; the model is shown them for the turn.</summary>
    public IReadOnlyList<MemoryFileBytes>? Pictures { get; set; }

    /// <summary>Why the entry stays closed (<see cref="MemoryOpenRefusals"/>); absent when it was opened.</summary>
    public string? Refused { get; set; }
}

/// <summary>One file of a private entry by its id, with its bytes: sealed as the store holds them, or in clear as its device opened them.</summary>
public sealed record MemoryFileBytes
{
    /// <summary>The file's id within its entry.</summary>
    public string Id { get; set; } = "";

    /// <summary>The bytes (base64).</summary>
    public byte[] Bytes { get; set; } = [];
}

/// <summary>What a private entry holds as its device sealed it, for that device to open: its text and each file's bytes.</summary>
public sealed record MemorySealedContent
{
    /// <summary>The sealed text (base64); absent when the entry has none.</summary>
    public byte[]? Body { get; set; }

    /// <summary>Each file's sealed bytes, by its id.</summary>
    public IReadOnlyList<MemoryFileBytes> Files { get; set; } = [];
}

/// <summary>A file kept with a memory entry.</summary>
public sealed record MemoryFileInfo
{
    /// <summary>The file's id within its entry.</summary>
    public string Id { get; set; } = "";

    /// <summary><c>image</c>, <c>text</c> or <c>document</c> (a PDF).</summary>
    public string Kind { get; set; } = "";

    /// <summary>The file's name, as the person's device gave it.</summary>
    public string Name { get; set; } = "";

    public string MimeType { get; set; } = "";

    public long Size { get; set; }
}

/// <summary>The bound a memory is written within. Nothing caps how many entries a person holds or how long one is.</summary>
public sealed record MemoryLimits
{
    /// <summary>The longest an entry's summary may be: a line of the memory block and of a search's listing.</summary>
    public int MaxSummaryLength { get; set; }
}

/// <summary>A parameter of a command.</summary>
public sealed record CommandOption
{
    public string Name { get; set; } = "";

    public string? Description { get; set; }

    public string Type { get; set; } = "string";

    public bool Required { get; set; }

    /// <summary>Whether a surface offers <see cref="Values"/> as choices.</summary>
    public bool Autocomplete { get; set; }

    public IReadOnlyList<string>? Values { get; set; }
}

/// <summary>A command the harness answers to.</summary>
public sealed record CommandInfo
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>Whether the command changes stored state rather than reading it.</summary>
    public bool Mutates { get; set; }

    public IReadOnlyList<CommandOption> Options { get; set; } = [];
}

/// <summary>The commands the harness answers to, in the order a surface shows them.</summary>
public sealed record CommandList
{
    public IReadOnlyList<CommandInfo> Commands { get; set; } = [];
}

/// <summary>The body of the request that runs a command.</summary>
public sealed record CommandRequest
{
    /// <summary>Who runs it, as the agent has verified them.</summary>
    public string Subject { get; set; } = "";

    /// <summary>The conversation the command acts on; required by the commands that act on one.</summary>
    public string? ConversationId { get; set; }

    /// <summary>The profile the conversation's turns run under, for <c>compact</c>; blank is the agent's current one.</summary>
    public string? ProfileHash { get; set; }

    /// <summary>A switch's state, <c>on</c> or <c>off</c>; absent toggles.</summary>
    public string? Argument { get; set; }
}

/// <summary>What running a command produced. Only <see cref="Message"/> is always present.</summary>
public sealed record CommandResult
{
    /// <summary>The command that ran.</summary>
    public string Command { get; set; } = "";

    /// <summary>What happened, in the assistant's words: the line a surface puts in the transcript.</summary>
    public string Message { get; set; } = "";

    /// <summary>The conversation <c>new</c> started.</summary>
    public string? ConversationId { get; set; }

    /// <summary>The conversation <c>new</c> started, as the conversation list shows it.</summary>
    public ConversationInfo? Conversation { get; set; }

    /// <summary>The state a switch now stands at, after <c>think</c>.</summary>
    public bool? State { get; set; }

    /// <summary>What <c>compact</c> did.</summary>
    public CompactionResult? Compaction { get; set; }

    /// <summary>The harness's commands, from <c>help</c>.</summary>
    public IReadOnlyList<CommandInfo>? Commands { get; set; }

    /// <summary>The person's memories, from <c>memory</c>.</summary>
    public IReadOnlyList<MemoryEntry>? Memories { get; set; }

    /// <summary>What the assistant knows about the person, from <c>profile</c>.</summary>
    public PersonProfile? Profile { get; set; }
}

/// <summary>The answer to <c>GET /status</c>.</summary>
public sealed record HarnessStatus
{
    public StatusBackend Backend { get; set; } = new();

    public StatusScheduler Scheduler { get; set; } = new();

    public IReadOnlyList<StatusProfile> Profiles { get; set; } = [];

    /// <summary>Every agent that has read a definition or run a turn since the harness started.</summary>
    public IReadOnlyList<StatusPluginUsage> Usage { get; set; } = [];

    /// <summary>The speech daemon as the harness last read it.</summary>
    public StatusSpeech Speech { get; set; } = new();
}

/// <summary>The model backend as the harness last saw it.</summary>
public sealed record StatusBackend
{
    /// <summary>
    /// The model id the harness requests (the server echoes whatever it is given). Absent until the
    /// backend has answered once.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>The server's slot count, as last read; 0 when the backend has none. Absent until the backend has answered once.</summary>
    public int? Slots { get; set; }

    /// <summary>The tokens one request has: the server's per-slot window, as last read. Absent until the backend has answered once.</summary>
    public int? SlotWindow { get; set; }

    /// <summary>When the backend last answered the harness's look at it; absent until it has.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>When the backend was last seen to restart, or came back from having been away; absent until it has.</summary>
    public DateTimeOffset? LastRestartSeen { get; set; }

    /// <summary>
    /// True while the backend is away: its host stopped it because nobody uses the assistant, and the next turn brings it
    /// back. Absent while it is there.
    /// </summary>
    public bool? Away { get; set; }

    /// <summary>The model profile the harness runs, and how it stands against the served model.</summary>
    public StatusModelProfile Profile { get; set; } = new();
}

/// <summary>
/// The model profile the harness runs: the family declared for it, what the backend detected of the served model, and
/// what the profile asks for that the backend does not carry.
/// </summary>
public sealed record StatusModelProfile
{
    /// <summary>The profile's model family, or <c>generic</c>.</summary>
    public string Family { get; set; } = "";

    /// <summary>The profile's variant; absent for the generic profile.</summary>
    public string? Variant { get; set; }

    /// <summary>The base prompt file the profile names.</summary>
    public string BasePrompt { get; set; } = "";

    /// <summary>The family the configuration declares; absent when it declares none.</summary>
    public string? DeclaredFamily { get; set; }

    /// <summary>The variant the configuration declares; absent when it declares none.</summary>
    public string? DeclaredVariant { get; set; }

    /// <summary>
    /// How the declaration stands against the served model: <c>unchecked</c>, <c>unknown</c> (the backend cannot
    /// probe, or did not answer), <c>confirmed</c>, <c>mismatch</c>, <c>detected</c> (nothing declared, a registered
    /// family served) or <c>unrecognised</c> (nothing declared, no registered family served).
    /// </summary>
    public string Detection { get; set; } = "";

    /// <summary>The family the served template belongs to; absent when none or unknown.</summary>
    public string? DetectedFamily { get; set; }

    /// <summary>When the served model was last inspected; absent before the first check.</summary>
    public DateTimeOffset? CheckedAt { get; set; }

    /// <summary>Each guard or setting the profile asks for that the backend does not carry.</summary>
    public IReadOnlyList<string> NotInForce { get; set; } = [];

    /// <summary>Each way the declaration could not be followed.</summary>
    public IReadOnlyList<string> Problems { get; set; } = [];
}

/// <summary>One slot, or the single lane of a backend without slots.</summary>
public sealed record StatusSlot
{
    /// <summary>The server's slot id; absent for a backend without slots.</summary>
    public int? Slot { get; set; }

    /// <summary>The prompt family the slot is assigned to; absent when none is.</summary>
    public string? Family { get; set; }

    public int Active { get; set; }

    public int Queued { get; set; }
}

/// <summary>The scheduler's reading.</summary>
public sealed record StatusScheduler
{
    public IReadOnlyList<StatusSlot> Slots { get; set; } = [];

    /// <summary>The slot each assigned prompt family returns to.</summary>
    public IReadOnlyDictionary<string, int> FamilySlots { get; set; } = new Dictionary<string, int>();

    /// <summary>Every family the scheduler has served or warmed; more than the slots means they take turns.</summary>
    public int KnownFamilies { get; set; }

    /// <summary>Whether more families are known than the backend has slots to keep warm.</summary>
    public bool Oversubscribed { get; set; }

    /// <summary>How many times a family lost its slot to another since the harness started.</summary>
    public long Evictions { get; set; }

    /// <summary>How many requests were refused because a queue was full.</summary>
    public long Rejected { get; set; }
}

/// <summary>A registered profile.</summary>
public sealed record StatusProfile
{
    public string Plugin { get; set; } = "";

    public string Hash { get; set; } = "";

    public int Tools { get; set; }

    public int Skills { get; set; }

    /// <summary>
    /// Whether the profile's prompt prefix is on a slot now: its warm-up succeeded, it holds a slot, and
    /// the backend has not restarted since.
    /// </summary>
    public bool Warm { get; set; }
}

/// <summary>What one agent's turns have cost since the harness started.</summary>
public sealed record StatusPluginUsage
{
    public string Plugin { get; set; } = "";

    /// <summary>Turns that ended, with a reply or without.</summary>
    public long Turns { get; set; }

    /// <summary>Model requests made, tool rounds included.</summary>
    public long Steps { get; set; }

    public long PromptTokens { get; set; }

    /// <summary>The prompt tokens read from the backend's cache, over the steps that reported it.</summary>
    public long CachedTokens { get; set; }

    public long CompletionTokens { get; set; }

    /// <summary>
    /// <see cref="CachedTokens"/> over the prompt tokens of the steps that reported it; absent when no
    /// step did.
    /// </summary>
    public double? PrefixReuseRatio { get; set; }
}

/// <summary>A file a person attached to a message: what an upload answers, and what a recorded turn lists.</summary>
public sealed record AttachmentInfo
{
    /// <summary>What a turn names it by, and what its bytes are read back by.</summary>
    public string Id { get; set; } = "";

    /// <summary><c>image</c>, <c>text</c> or <c>document</c> (a PDF).</summary>
    public string Kind { get; set; } = "";

    /// <summary>The file's name, as the person's device gave it.</summary>
    public string Name { get; set; } = "";

    /// <summary><c>image/png</c>, <c>image/jpeg</c>, <c>text/plain</c> or <c>application/pdf</c>.</summary>
    public string MimeType { get; set; } = "";

    /// <summary>The size of its bytes as kept.</summary>
    public long Size { get; set; }
}

/// <summary>The bounds every party to an upload reads it under.</summary>
public static class AttachmentUploads
{
    /// <summary>
    /// The largest upload body the harness or the front reads, in bytes: the largest picture a message
    /// may carry by default. A surface shrinks a picture to the size the model reads it at before it
    /// uploads it (2048 pixels on its longer side), which comes to a megabyte or so; this is the room
    /// for one that has not.
    /// </summary>
    public const int MaxBytes = 8 * 1024 * 1024;
}

/// <summary>
/// What a message may carry: the answer of <c>GET /attachments/limits</c>, which a surface offers its
/// person what to attach by and checks a file against before it uploads it.
/// </summary>
public sealed record AttachmentLimits
{
    /// <summary>Whether the model reads images. False when it has no vision projector, or the harness cannot tell what one costs.</summary>
    public bool Images { get; set; }

    /// <summary>The image types an upload is taken as: <c>image/png</c> and <c>image/jpeg</c>. Anything else is converted by the surface first.</summary>
    public IReadOnlyList<string> ImageTypes { get; set; } = [];

    /// <summary>The most images one message carries.</summary>
    public int MaxImages { get; set; }

    /// <summary>The largest image an upload takes, in bytes.</summary>
    public long MaxImageBytes { get; set; }

    /// <summary>The most pixels an image may have, width times height.</summary>
    public long MaxImagePixels { get; set; }

    /// <summary>The tokens of the window an image takes, whatever its size.</summary>
    public int ImageTokens { get; set; }

    /// <summary>The most tokens the text files of one message come to together.</summary>
    public int MaxTextTokens { get; set; }

    /// <summary>The largest text file an upload takes, in bytes.</summary>
    public long MaxTextBytes { get; set; }

    /// <summary>
    /// The document types an upload is taken as: <c>application/pdf</c>. A document is read as its text, which counts
    /// toward <see cref="MaxTextTokens"/>: a message carries its first pages while they fit.
    /// </summary>
    public IReadOnlyList<string> DocumentTypes { get; set; } = [];

    /// <summary>The largest document an upload takes, in bytes: the size an image may be.</summary>
    public long MaxDocumentBytes { get; set; }
}

/// <summary>
/// The answer to <c>GET</c> and <c>DELETE /people/{subject}/holdings</c>: what the harness keeps of a person under the agent.
/// After a <c>DELETE</c> it is what is still there, which is nothing when all of it was erased.
/// </summary>
public sealed record PersonHoldings
{
    /// <summary>The conversations their list shows.</summary>
    public int Conversations { get; set; }

    /// <summary>The files they attached and the pictures drawn for them.</summary>
    public int Attachments { get; set; }

    /// <summary>What the agent remembers of them.</summary>
    public int Memories { get; set; }

    /// <summary>The files kept with it.</summary>
    public int MemoryFiles { get; set; }

    /// <summary>Their monitors that stand.</summary>
    public int Monitors { get; set; }

    /// <summary>What their files take, in bytes.</summary>
    public long Bytes { get; set; }

    /// <summary>The most their files may take; absent when there is no limit.</summary>
    public long? LimitBytes { get; set; }
}
