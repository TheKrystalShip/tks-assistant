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

    /// <summary>
    /// The name this install gives itself in a conversation's <c>moved</c> entries (<c>Harness:Home</c>): its id,
    /// which no other install and not the server shares.
    /// </summary>
    public required string Home { get; init; }

    /// <summary>Settings by their configuration key, as <c>appsettings.json</c> would give them (<c>Harness:…</c>, <c>LlmAgent:…</c>).</summary>
    public Dictionary<string, string>? Settings { get; init; }
}

public sealed record RegisterProfileCall(string Plugin, PluginProfile Profile);

public sealed record RegisterProfileReply(string? Hash, HarnessError? Error);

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

public sealed record MemoriesCall(string Subject);

public sealed record MemoriesReply(MemoryList? Memories, HarnessError? Error);

public sealed record WriteMemoryCall(string Plugin, string Subject, string Key, MemoryWrite Write);

public sealed record MemoryReply(MemoryEntry? Memory, HarnessError? Error);

public sealed record ForgetMemoryCall(string Subject, string Key);

public sealed record PersonCall(string Plugin, string Subject);

public sealed record PersonReply(PersonProfile? Person, HarnessError? Error);

public sealed record WritePersonFactCall(string Plugin, string Subject, string Key, PersonFactWrite Write);

public sealed record PersonFactReply(PersonFact? Fact, HarnessError? Error);

public sealed record ClearPersonFactCall(string Plugin, string Subject, string Key);




public sealed record ApprovalsCall(string Plugin, string Subject);

public sealed record ApprovalsReply(PermissionList? Permissions, HarnessError? Error);

public sealed record WorkCall(string Plugin);

/// <summary>A person's conversation's inbox: listed, or one input changed between steer and queue or cancelled.</summary>
public sealed record InboxCall(string Plugin, string Subject, string ConversationId, string? InputId = null, string? Delivery = null);

public sealed record InboxReply(ConversationInbox? Inbox, HarnessError? Error);

public sealed record WorkReply(PluginWork? Work, HarnessError? Error);

public sealed record RemoveApprovalCall(string Plugin, string Subject, string Id);

/// <summary><c>rules.list</c>: a conversation's own rules.</summary>
public sealed record ConversationRulesCall(string Plugin, string Subject, string ConversationId);

/// <summary><c>rules.set</c>: allows one of a conversation's offered rules, or takes it back.</summary>
public sealed record SetConversationRuleCall(string Plugin, string Subject, string ConversationId, ConversationRulePost Rule);

/// <summary>The answer of <c>rules.list</c> and <c>rules.set</c>.</summary>
public sealed record ConversationRulesReply(ConversationRuleList? Rules, HarnessError? Error);

public sealed record BranchCall(string Plugin, string Subject, string ConversationId, BranchConversationRequest Branch);

public sealed record BranchReply(ConversationInfo? Conversation, bool Created, HarnessError? Error);

public sealed record RateCall(string Plugin, string Subject, string ConversationId, long RecordId, FeedbackRequest Feedback);

public sealed record MoveCall(string Plugin, string Subject, string ConversationId);

public sealed record MoveReply(ConversationInfo? Conversation, HarnessError? Error);

public sealed record HideCall(string Plugin, string Subject, string ConversationId);

public sealed record ReadConversationCall(string Plugin, string Subject, string ConversationId);

public sealed record ReadConversationReply(ConversationHistory? Conversation, HarnessError? Error);

public sealed record ListConversationsCall(string Plugin, string Subject);

public sealed record ListConversationsReply(ConversationList? Conversations, HarnessError? Error);

/// <summary>The cursor and page size of a sync read; <paramref name="Plugin"/> is the plugin the entries are of.</summary>
public sealed record SyncPullCall(string Plugin, string Subject, long After, int? Limit);

public sealed record SyncConversationsReply(ConversationSyncPage? Page, HarnessError? Error);

public sealed record SyncKeyedReply(KeyedSyncPage? Page, HarnessError? Error);

public sealed record SyncApprovalsReply(ApprovalSyncPage? Page, HarnessError? Error);

public sealed record SyncPushConversationsCall(string Plugin, string Subject, ConversationSyncPush Push);

public sealed record SyncPushKeyedCall(string Plugin, string Subject, KeyedSyncPush Push);

public sealed record SyncPushApprovalsCall(string Plugin, string Subject, ApprovalSyncPush Push);

public sealed record SyncWriteReply(SyncWriteResult? Result, HarnessError? Error);

/// <summary>The reply of a method that answers nothing but whether it was refused.</summary>
public sealed record DoneReply(HarnessError? Error);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NativeOpen))]
[JsonSerializable(typeof(RegisterProfileCall))]
[JsonSerializable(typeof(RegisterProfileReply))]
[JsonSerializable(typeof(StartTurnCall))]
[JsonSerializable(typeof(StartTurnReply))]
[JsonSerializable(typeof(FollowCall))]
[JsonSerializable(typeof(WorkCall))]
[JsonSerializable(typeof(InboxCall))]
[JsonSerializable(typeof(InboxReply))]
[JsonSerializable(typeof(WorkReply))]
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
[JsonSerializable(typeof(PersonCall))]
[JsonSerializable(typeof(PersonReply))]
[JsonSerializable(typeof(WritePersonFactCall))]
[JsonSerializable(typeof(PersonFactReply))]
[JsonSerializable(typeof(ClearPersonFactCall))]
[JsonSerializable(typeof(ApprovalsCall))]
[JsonSerializable(typeof(ApprovalsReply))]
[JsonSerializable(typeof(RemoveApprovalCall))]
[JsonSerializable(typeof(ConversationRulesCall))]
[JsonSerializable(typeof(SetConversationRuleCall))]
[JsonSerializable(typeof(ConversationRulesReply))]
[JsonSerializable(typeof(BranchCall))]
[JsonSerializable(typeof(BranchReply))]
[JsonSerializable(typeof(RateCall))]
[JsonSerializable(typeof(MoveCall))]
[JsonSerializable(typeof(MoveReply))]
[JsonSerializable(typeof(HideCall))]
[JsonSerializable(typeof(ReadConversationCall))]
[JsonSerializable(typeof(ReadConversationReply))]
[JsonSerializable(typeof(ListConversationsCall))]
[JsonSerializable(typeof(ListConversationsReply))]
[JsonSerializable(typeof(SyncPullCall))]
[JsonSerializable(typeof(SyncConversationsReply))]
[JsonSerializable(typeof(SyncKeyedReply))]
[JsonSerializable(typeof(SyncApprovalsReply))]
[JsonSerializable(typeof(SyncPushConversationsCall))]
[JsonSerializable(typeof(SyncPushKeyedCall))]
[JsonSerializable(typeof(SyncPushApprovalsCall))]
[JsonSerializable(typeof(SyncWriteReply))]
[JsonSerializable(typeof(DoneReply))]
internal sealed partial class NativeJsonContext : JsonSerializerContext;
