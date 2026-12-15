namespace TheKrystalShip.Llm.Models;

/// <summary>What a <see cref="ConversationEntry"/> carries.</summary>
public enum ConversationEntryKind
{
    /// <summary>A completed model↔tool turn (a <see cref="ConversationTurnRecord"/>).</summary>
    Turn,

    /// <summary>A compaction checkpoint: a summary of the conversation up to this point.</summary>
    Checkpoint
}

/// <summary>
/// One element of a conversation's append-only history log. Entries are per-turn <i>deltas</i> (a
/// turn's own content, or a checkpoint summary) appended in order — never updated, trimmed, or
/// replaced. The full conversation is the ordered sequence of entries; the model context is the
/// replay of entries from the latest <see cref="ConversationEntryKind.Checkpoint"/> forward.
/// </summary>
public sealed record ConversationEntry
{
    public required ConversationEntryKind Kind { get; init; }

    /// <summary>
    /// The entry's durable id in the log — the handle that addresses ONE turn. A turn is otherwise
    /// identifiable only by its position, which is no use to anything that has to name a specific
    /// answer later (rating it, linking to it). <c>0</c> for an entry that was constructed rather than
    /// read back from storage.
    /// </summary>
    public long Id { get; init; }

    /// <summary>When the entry was appended (turn completion, or checkpoint creation).</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The turn payload when <see cref="Kind"/> is <see cref="ConversationEntryKind.Turn"/>; else <c>null</c>.</summary>
    public ConversationTurnRecord? Turn { get; init; }

    /// <summary>The summary when <see cref="Kind"/> is <see cref="ConversationEntryKind.Checkpoint"/>; else <c>null</c>.</summary>
    public string? CheckpointSummary { get; init; }

    /// <summary>
    /// The verdict its owner left on this turn, when they left one; <c>null</c> when unrated (the
    /// overwhelmingly common case — an unrated turn is not a neutral one).
    /// </summary>
    public TurnFeedback? Feedback { get; init; }

    /// <summary>
    /// The stored key of the conversation that holds the entry, set only on an entry a branch inherits
    /// from the conversation it was made from. Feedback and decisions on such an entry are recorded under
    /// it. <c>null</c> on an entry of the conversation that was read.
    /// </summary>
    public string? HomeConversationId { get; init; }

    /// <summary>
    /// Whether the turn is the first after a rewind that took back turns and differs, in its words or its files, from the message it replaced.
    /// </summary>
    public bool Edited { get; init; }

    /// <summary>
    /// The message id of the turn that took this turn's place, for a turn cancelled because the person's utterance went on and
    /// a joined turn answered the whole of it. The turn stays in the record and is left out of what the model reads;
    /// <c>null</c> on every other turn.
    /// </summary>
    public string? SupersededBy { get; init; }

    public static ConversationEntry ForTurn(ConversationTurnRecord turn) =>
        new() { Kind = ConversationEntryKind.Turn, CreatedAt = turn.CompletedAt, Turn = turn };

    /// <summary>
    /// For a checkpoint, the id of the oldest turn that still replays verbatim after the summary: the
    /// verbatim tail a compaction keeps. <c>null</c> when nothing before the checkpoint replays.
    /// </summary>
    public long? ReplayFromId { get; init; }

    public static ConversationEntry ForCheckpoint(
        string summary, DateTimeOffset createdAt, long? replayFromId = null) =>
        new()
        {
            Kind = ConversationEntryKind.Checkpoint,
            CreatedAt = createdAt,
            CheckpointSummary = summary,
            ReplayFromId = replayFromId,
        };
}
