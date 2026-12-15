using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The canonical, append-only conversation history: an ordered log of per-turn deltas and compaction
/// checkpoints (<see cref="ConversationEntry"/>). It is BOTH the model's continuity memory AND the
/// durable, examinable record for self-improvement — one log, never trimmed, never overwritten.
/// <para>
/// Storage is the full history; what the model replays is a <em>projection</em>: the latest checkpoint
/// summary plus the user/assistant text of the turns after it (<see cref="GetModelContextAsync"/>).
/// Compaction is non-destructive — it appends a checkpoint (<see cref="AddCheckpointAsync(string, string, string, long?, CancellationToken)"/>), it does not
/// erase prior turns. The system prompt is NOT stored here; it is rebuilt fresh each turn.
/// </para>
/// <para>
/// A conversation is identified by a <b>plugin</b> and a conversation id together. Every method takes
/// the plugin first and acts only on that plugin's conversations: the same id under two plugins
/// is two conversations, and nothing one plugin asks reaches the other's. The plugin is the
/// caller's own identity, never a value that arrived from a person or a model.
/// </para>
/// </summary>
public interface IConversationStore
{
    /// <summary>
    /// One <see cref="ConversationSummary"/> per conversation of <paramref name="plugin"/> under
    /// <paramref name="scopeKey"/> — the key itself and every conversation whose id begins with
    /// <c><paramref name="scopeKey"/>:</c> (its per-chat children), most-recently-active first. This is
    /// the reverse-path index: a surface passes its per-user scope (e.g. <c>web:{userId}</c>) to
    /// enumerate that user's chats for a history list, without loading any transcript. The <c>:</c>
    /// boundary keeps <c>web:{user}</c> from matching a different <c>web:{user2}</c> whose id merely
    /// shares a prefix. Empty when nothing matches.
    /// <para>
    /// Soft-deleted conversations are excluded unless <paramref name="includeDeleted"/> is set — a
    /// review surface asks for them (they are retained in full, and a hidden one is exactly what a
    /// tuning review wants to see), a user's own history list does not.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string plugin, string scopeKey, bool includeDeleted = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every conversation of <paramref name="plugin"/>, whoever holds it, most-recently-active first. For
    /// a review that reads across people; <paramref name="includeDeleted"/> keeps the soft-deleted ones,
    /// flagged on each summary.
    /// </summary>
    Task<IReadOnlyList<ConversationSummary>> ListAllConversationsAsync(
        string plugin, bool includeDeleted = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every turn of <paramref name="plugin"/> completed from <paramref name="from"/> (inclusive) to
    /// <paramref name="until"/> (exclusive), oldest first, each carrying the verdict that stands for it.
    /// A turn's conversation is the <see cref="ConversationTurnRecord.ConversationId"/> it records. The
    /// soft-deleted conversations' turns are included: they are part of what the assistant did.
    /// </summary>
    Task<IReadOnlyList<ConversationEntry>> ListTurnsAsync(
        string plugin, DateTimeOffset? from = null, DateTimeOffset? until = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// One <see cref="ConversationActor"/> per distinct <c>{surfacePrefix}:{user}</c> namespace in the
    /// plugin's log, most-recently-active first — the reverse of <see cref="ListConversationsAsync"/>,
    /// which needs a scope key the caller already knows. This is what lets a review surface enumerate
    /// WHO has talked to the assistant: the store keeps no user registry, so the answer is derived from
    /// the ids themselves. Counts include soft-deleted conversations
    /// (<see cref="ConversationActor.DeletedCount"/> says how many). Empty when the surface has none.
    /// </summary>
    Task<IReadOnlyList<ConversationActor>> ListActorsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default);

    /// <summary>
    /// The whole-corpus roll-up for one surface of one plugin — outcome mix, answer-time
    /// distribution, per-tool behaviour, prompt-version buckets and daily volume — derived on demand
    /// from the same append-only log the transcripts come from, so a figure here can never disagree
    /// with the turns behind it. Soft-deleted conversations are <b>included</b>: their turns are part of
    /// what the assistant actually did, and excluding them would understate the corpus a review is
    /// judging. Distribution figures are null when nothing was measured (see
    /// <see cref="ConversationStats"/>).
    /// </summary>
    Task<ConversationStats> GetStatsAsync(
        string plugin, string surfacePrefix, CancellationToken cancellationToken = default);

    /// <summary>
    /// The full conversation history (turns and checkpoints), oldest first — for display and analysis.
    /// A turn that has steps and no end is a turn entry of outcome <see cref="TurnOutcome.Unfinished"/>, at the
    /// place its first step was written. Empty when the conversation is unknown to this plugin.
    /// </summary>
    Task<IReadOnlyList<ConversationEntry>> GetHistoryAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The messages the model should replay as context: the latest checkpoint's summary (if any) as a
    /// leading assistant message behind its lead-in, then the turns the checkpoint keeps and every turn
    /// after it (or the whole conversation when there is no checkpoint), each projected by <see cref="Conversation.ModelContextProjection"/> — prompt, tool
    /// calls, reply. A past call's output and the model's thinking are never replayed. The unfinished turn this harness
    /// runs or resumes is not part of it (<see cref="GetUnfinishedAsync"/>); any other unfinished turn is, as it stands
    /// (<see cref="GetReplayAsync"/>).
    /// <para>
    /// <paramref name="attributeSpeakers"/> prefixes each replayed user message with the display name
    /// recorded against that turn (<see cref="SpeakerAttribution"/>) — for a conversation several
    /// people share, where an unlabelled transcript reads as one person having said all of it. The
    /// caller decides, because whether a conversation is shared is a property of the key it was
    /// opened under, not of what happens to be in it yet: measured from the turns instead, a room in
    /// which only one person has spoken so far would replay unlabelled while the live prompt arrived
    /// labelled, and the model would meet two spellings of the same conversation. Default false
    /// replays exactly as a one-participant conversation always has.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<LlmMessage>> GetModelContextAsync(
        string plugin, string conversationId, bool attributeSpeakers = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends one completed turn (the canonical per-turn delta) to the history log, returning the
    /// entry id it was stored under — the handle that addresses this turn specifically. The caller
    /// hands that id to the surface so a client can act on the answer it just received (rate it)
    /// without having to guess which turn "the last one" was.
    /// </summary>
    Task<long> AppendTurnAsync(
        string plugin, ConversationTurnRecord turn, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a turn that writes its steps as they complete: appends the turn's head (its prompt, attachments and
    /// the rest of the record that is known before it ends), which carries <see cref="ConversationTurnRecord.TurnKey"/>.
    /// The turn is unfinished until <see cref="AppendTurnAsync"/> writes a record with the same key.
    /// </summary>
    Task AppendTurnStartAsync(
        string plugin, ConversationTurnRecord head, CancellationToken cancellationToken = default);

    /// <summary>Appends one model response that called tools to its turn (<see cref="TurnStep"/>).</summary>
    Task AppendTurnStepAsync(string plugin, TurnStep step, CancellationToken cancellationToken = default);

    /// <summary>Appends one tool call's result to its turn (<see cref="TurnResult"/>).</summary>
    Task AppendTurnResultAsync(string plugin, TurnResult result, CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversation's newest turn that has steps and no end, when no turn follows it,
    /// with the rounds it finished; null otherwise. A conversation with a turn running reads that turn here, so a
    /// caller resumes only a conversation it knows nothing runs on.
    /// </summary>
    Task<UnfinishedTurn?> GetUnfinishedAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every conversation of <paramref name="plugin"/> whose newest turn is an unfinished one, as
    /// <see cref="GetUnfinishedAsync"/> finds it, and that is not hidden: the work a harness that stopped mid-turn left
    /// to resume.
    /// </summary>
    Task<IReadOnlyList<UnfinishedConversation>> ListUnfinishedAsync(string plugin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the unfinished turns, except the one whose key is <paramref name="exceptKey"/>,
    /// as <see cref="TurnOutcome.Interrupted"/>, each with an end entry that refers to the steps it wrote. A call that
    /// has no result gets one first, the cut-off answer (<see cref="TheKrystalShip.Llm.Conversation.ConversationOptions.CutCallNote"/>), so the turn
    /// replays with every call it made. An unfinished turn a later turn follows is left as it is. Returns how many it ended.
    /// </summary>
    Task<int> InterruptUnfinishedAsync(
        string plugin, string conversationId, string? exceptKey = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversation's last turn, when a continuation may pick it up from there: an interrupted turn. Null when the last turn is any other, or the conversation has none.
    /// </summary>
    Task<ConversationEntry?> GetContinuationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a compaction checkpoint carrying <paramref name="summary"/>. Non-destructive: prior
    /// turns remain in the history; subsequent <see cref="GetModelContextAsync"/> replays from here forward.
    /// </summary>
    Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a checkpoint that keeps a verbatim tail: the turn <paramref name="replayFromTurnId"/> and
    /// every turn after it replay in full behind the summary, and the turns before it are folded into
    /// the summary. A null id keeps nothing, exactly as
    /// <see cref="AddCheckpointAsync(string, string, string, CancellationToken)"/> does.
    /// </summary>
    Task AddCheckpointAsync(
        string plugin, string conversationId, string summary, long? replayFromTurnId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// What the conversation replays, as turn entries with their ids: the latest checkpoint's summary
    /// and the turns after it, including the verbatim tail the checkpoint keeps.
    /// <see cref="GetModelContextAsync"/> is the projection of this. An unfinished turn a later turn follows is in it
    /// as it stands (its calls without a result read as cut off); the unfinished turn that runs or resumes is not.
    /// </summary>
    Task<ConversationReplay> GetReplayAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the conversation over: subsequent <see cref="GetModelContextAsync"/> replays nothing that came
    /// before this point. Non-destructive in exactly the way <see cref="AddCheckpointAsync(string, string, string, CancellationToken)"/> is — every turn
    /// stays in the history, and a transcript still shows the whole thing.
    /// </summary>
    /// <remarks>
    /// <b>It is a checkpoint carrying no summary</b>, which is what makes it one mechanism rather than
    /// two: compaction folds the history into a briefing and replays that, this folds it into silence.
    /// <para>
    /// This — not <see cref="SoftDeleteAsync"/> — is what clearing a conversation means. A tombstone hides a
    /// conversation from a listing and the model goes on remembering every word of it.
    /// </para>
    /// <para>
    /// For a conversation whose id is <em>derived</em> rather than chosen — a chat room keyed to the
    /// place it happens in — this is also the only way to start fresh: there is no second id to move to,
    /// because the next thing said in that room resolves back to the same key.
    /// </para>
    /// </remarks>
    Task ResetAsync(string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a conversation: stops it appearing in <see cref="ListConversationsAsync"/> WITHOUT erasing
    /// any turn — the append-only history (the self-improvement corpus) is preserved in full. Append-only
    /// and idempotent; a later <see cref="AppendTurnAsync"/> to the same id (a resume) supersedes the
    /// soft-delete and the conversation reappears. <see cref="GetHistoryAsync"/> still returns its transcript.
    /// </summary>
    Task SoftDeleteAsync(string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the owner's verdict on one turn, or clears it when <paramref name="rating"/> is
    /// <c>null</c>. Append-only and latest-wins, like the soft-delete tombstone: re-rating appends,
    /// it never rewrites the turn, and the turn record itself is untouched either way.
    /// <para>
    /// <paramref name="turnId"/> is checked to be a turn <b>of <paramref name="conversationId"/> under
    /// <paramref name="plugin"/></b> and <c>false</c> is returned when it is not. Entry ids are
    /// sequential across the whole log, so without that check a caller scoped to its own conversation
    /// could still rate someone else's turn by naming a neighbouring id.
    /// </para>
    /// </summary>
    Task<bool> SetTurnFeedbackAsync(
        string plugin, string conversationId, long turnId, TurnFeedbackRating? rating, string? note,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the turn started with <paramref name="messageId"/> was superseded by the one started with
    /// <paramref name="byMessageId"/>: the person's utterance went on and the joined turn answers the whole of it. Append-only,
    /// like a verdict, and matched to the turn by message id, so it holds whether or not the turn's record is written yet. The
    /// history still shows the turn (<see cref="ConversationEntry.SupersededBy"/>); <see cref="GetReplayAsync"/> and
    /// <see cref="GetModelContextAsync"/> leave it out.
    /// </summary>
    Task SupersedeTurnAsync(
        string plugin, string conversationId, string messageId, string byMessageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records how the change named by <paramref name="handle"/> ended (<see cref="ConfirmationStatus"/>),
    /// with <paramref name="result"/> as the words the person was given. Append-only and latest-wins, like
    /// a verdict: the history reads it back attached to the recorded call that made the change
    /// (<see cref="RecordedToolCall.Pending"/>), and the turn's own record is never rewritten. A handle no
    /// recorded call carries is read by nothing, which is what lets a change settle while the turn that
    /// made it is still running.
    /// </summary>
    Task RecordConfirmationAsync(
        string plugin, string conversationId, string handle, string status, string? result,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversation whose recorded call made the change named by <paramref name="handle"/>, in any person's
    /// conversations under <paramref name="plugin"/>; null when no recorded call carries it. A handle is 32 random hex
    /// characters, so a hit is the one change that holds it.
    /// </summary>
    Task<string?> FindChangeConversationAsync(string plugin, string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// The switches standing on <paramref name="conversationId"/>, resolved latest-wins per field. A
    /// field is null when nothing has ever set it, which the caller reads as "use the configured
    /// default" — never as <c>false</c>. Unknown conversations answer
    /// <see cref="ConversationPreferences.Unset"/> rather than throwing: a conversation that does not
    /// exist yet has set nothing, which is the same answer.
    /// </summary>
    Task<ConversationPreferences> GetPreferencesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversation's own rules as they stand: for each permission ever allowed or taken back in it, the newest
    /// change, oldest change first. An unknown conversation has none.
    /// </summary>
    Task<IReadOnlyList<ConversationRuleState>> GetRulesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every change of the conversation's own rules, each allow and each take-back, oldest first: the entries
    /// <see cref="GetRulesAsync"/> folds. An unknown conversation has none.
    /// </summary>
    Task<IReadOnlyList<ConversationRuleState>> ListRuleChangesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records what one memory review of the conversation did (<see cref="MemoryReviewRecord"/>), as an append, whether it
    /// wrote anything or not. It is bookkeeping about the conversation, not activity in it.
    /// </summary>
    Task RecordMemoryReviewAsync(
        string plugin, string conversationId, MemoryReviewRecord review, CancellationToken cancellationToken = default);

    /// <summary>The memory reviews recorded on the conversation itself (a branch holds none of its parent's), oldest first.</summary>
    Task<IReadOnlyList<MemoryReviewRecord>> ListMemoryReviewsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many turns the person started and that ended with a reply (<see cref="TurnOutcome.Ok"/>) the conversation holds since
    /// its last recorded memory review; all of them when it has none. A turn nobody started, or one that was cut off, is not counted.
    /// </summary>
    Task<int> CountAttendedTurnsSinceReviewAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>Adds a schedule to the conversation (<see cref="ScheduleSpec"/>), as an append.</summary>
    Task AddScheduleAsync(string plugin, string conversationId, ScheduleSpec schedule, CancellationToken cancellationToken = default);

    /// <summary>Removes one of the conversation's schedules, by <paramref name="by"/> (<c>person</c> or <c>assistant</c>).</summary>
    Task RemoveScheduleAsync(
        string plugin, string conversationId, string scheduleId, string by, DateTimeOffset at,
        CancellationToken cancellationToken = default);

    /// <summary>Records what came of one due time of a schedule.</summary>
    Task RecordScheduleRunAsync(string plugin, string conversationId, ScheduleRun run, CancellationToken cancellationToken = default);

    /// <summary>
    /// The schedules made in a conversation (<paramref name="conversationId"/>), in every conversation of a plugin, or,
    /// with neither, in every conversation the store holds, in the order they were made, removed ones included.
    /// </summary>
    Task<IReadOnlyList<ScheduleState>> ListSchedulesAsync(
        string? plugin, string? conversationId, CancellationToken cancellationToken = default);

    /// <summary>Records that <paramref name="spec"/>'s conversation is a sub-agent of <paramref name="parentId"/>, as an append to the parent.</summary>
    Task AddSubagentAsync(string plugin, string parentId, SubagentSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// The sub-agents of <paramref name="parentId"/>, or, with <paramref name="scopeKey"/>, of every conversation of that
    /// scope (<c>surface:user</c>), oldest first.
    /// </summary>
    Task<IReadOnlyList<SubagentLink>> ListSubagentsAsync(
        string plugin, string? parentId, string? scopeKey, CancellationToken cancellationToken = default);

    /// <summary>The link of <paramref name="childId"/> to its parent; null when it is not a sub-agent.</summary>
    Task<SubagentLink?> FindSubagentAsync(string plugin, string childId, CancellationToken cancellationToken = default);

    /// <summary>Records that the sub-agent went idle or was stopped, as an append to its own conversation.</summary>
    Task RecordSubagentReportAsync(
        string plugin, string childId, SubagentReport report, CancellationToken cancellationToken = default);

    /// <summary>The sub-agent's latest report; null when it has made none.</summary>
    Task<SubagentReport?> GetSubagentReportAsync(string plugin, string childId, CancellationToken cancellationToken = default);

    /// <summary>Records that the conversation allows <paramref name="permission"/>, or no longer does, as an append.</summary>
    Task SetRuleAsync(
        string plugin, string conversationId, string permission, string title, bool allowed, DateTimeOffset at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a change to one or both switches, as an append. <paramref name="delta"/> is read as a
    /// delta: a null field says nothing about that switch and leaves what stands, so the two can be
    /// set independently without a read-modify-write. A delta that says nothing at all writes nothing.
    /// </summary>
    Task SetPreferencesAsync(
        string plugin, string conversationId, ConversationPreferences delta,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings a conversation into being before it holds any turn, so it exists, lists, and is
    /// resumable from another device the moment it is started. Returns whether this call created it —
    /// <c>false</c> when the id was already known to this plugin, which makes starting a conversation
    /// idempotent rather than an error to be handled.
    /// </summary>
    Task<bool> CreateConversationAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes <paramref name="branchId"/> a branch of <paramref name="parentId"/>: a conversation that holds
    /// the parent's turns through <paramref name="throughRecordId"/> (none when null) and continues from
    /// there. Nothing is copied: the branch's history, replay and model context read the parent's entries
    /// up to the cut, through the parent's own cut when it is a branch itself, and then the branch's own.
    /// A parent's checkpoint at or before the cut applies to the branch; one after it does not. The branch
    /// lists once it holds a turn of its own.
    /// </summary>
    Task<BranchOutcome> CreateBranchAsync(
        string plugin, string parentId, string branchId, long? throughRecordId,
        CancellationToken cancellationToken = default);

    /// <summary>Where the conversation was branched from; null when it is not a branch.</summary>
    Task<BranchSource?> GetBranchSourceAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The conversations <paramref name="conversationId"/> is made from, nearest first: its parent, the
    /// parent's parent, and so on. Empty when it is not a branch.
    /// </summary>
    Task<IReadOnlyList<string>> ListAncestorsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The branches made from <paramref name="conversationId"/> that hold a turn of their own and are not
    /// deleted, oldest first.
    /// </summary>
    Task<IReadOnlyList<BranchListing>> ListBranchesAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <paramref name="throughRecordId"/> is a cut a rewind may take: 0, or a turn the conversation shows (its own, or
    /// one it inherits through a branch's cut, and not one an earlier rewind took back).
    /// </summary>
    Task<bool> CanRewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the conversation back to <paramref name="throughRecordId"/>, the last turn it keeps (0 keeps none), as one
    /// <c>rewound</c> entry. Every turn, checkpoint and step of the conversation after the cut that precedes the entry stops
    /// reading in its history, replay and model context, and stays in the store; bookkeeping, verdicts and decisions are
    /// unaffected. Rewinds compose: each hides what lies between its cut and itself. A cut the conversation does not show
    /// writes nothing.
    /// </summary>
    Task<RewindOutcome> RewindAsync(
        string plugin, string conversationId, long throughRecordId, CancellationToken cancellationToken = default);

    /// <summary>The conversation's latest rewind and what it took back; null when it was never rewound.</summary>
    Task<RewindState?> GetRewindAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rewrites every stored result of <paramref name="tool"/> in <paramref name="plugin"/>'s conversations whose key
    /// starts with <paramref name="conversationPrefix"/> and whose text holds <paramref name="marker"/>: the text the model
    /// read becomes <paramref name="replacement"/>, in the turn's record and in the result recorded as the call answered.
    /// Answers how many stored entries changed. How a person's forgotten memory leaves the conversations that read it.
    /// </summary>
    Task<int> RedactResultsAsync(
        string plugin, string conversationPrefix, string tool, string marker, string replacement,
        CancellationToken cancellationToken = default);
}
