namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Configuration options for conversation memory.
/// </summary>
public class ConversationOptions
{
    public const string Section = "Conversation";

    /// <summary>
    /// Filesystem path to the SQLite database that holds the canonical conversation history
    /// (<see cref="SqliteConversationStore"/>). A host points this at its durable state dir (the deployed
    /// Service uses its state directory). When null/blank the store defaults to a file beside the host
    /// binary, so it always has a home.
    /// </summary>
    public string? DatabasePath { get; set; }

    /// <summary>
    /// The name of the harness this store belongs to, written on every turn it starts (<c>Writer</c> of the turn record).
    /// Null when the host names none: the turns written then carry no writer, and every unfinished turn reads as this
    /// store's own.
    /// </summary>
    public string? Home { get; set; }

    /// <summary>
    /// The answer written as the result of a call a turn never saw answered: the call may or may not have run. It is
    /// written into the store's own turns when they are ended, and shown in place of the result of a call of another
    /// harness's unfinished turn, which is never written there.
    /// </summary>
    public string CutCallNote { get; set; } =
        "The turn was cut off before this call answered, so it did not complete as far as is recorded. It may or may "
        + "not have run: check what it was meant to change before repeating it, or tell the person.";

    // NOTE: there is deliberately no rolling-window or idle-timeout knob. The history is the append-only
    // canon (full, never trimmed); compaction bounds the MODEL context via checkpoints, not by deleting
    // history — and a checkpoint carrying no summary is how a conversation starts over without moving to
    // a new id. When a checkpoint is written is decided before each request, against the slot's window
    // (ContextFitter, Llm:Context). See SqliteConversationStore / ConversationCompactor.
}
