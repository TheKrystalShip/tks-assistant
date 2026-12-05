namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Configuration for durable memory — what the assistant writes down in one conversation and reads
/// back in later ones.
/// </summary>
/// <remarks>
/// There is deliberately no <c>DatabasePath</c> here. Memories live in the same SQLite file as the
/// conversation history (<see cref="ConversationOptions.DatabasePath"/>), alongside the pending
/// confirmations and the session registry — one file is one thing to back up, and a second path would
/// let a host point the two halves of the same assistant's state at different disks.
/// </remarks>
public class MemoryOptions
{
    public const string Section = "Memory";

    /// <summary>
    /// The longest a memory's one-line summary may be. The summary is the line the memory block shows every turn and
    /// the line a search lists, so the bound is a line's, never a limit on what is kept: the body holds the rest.
    /// </summary>
    public int MaxSummaryLength { get; set; } = 200;
}
