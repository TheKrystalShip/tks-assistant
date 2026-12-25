namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One thing the assistant wrote down about a person, to be read back in later conversations.
/// <para>
/// A memory carries what it was <b>told</b>, never what a tool <b>measured</b>. Preferences,
/// decisions, standing instructions, corrections and the words a person uses for things all keep their
/// meaning months later; a port, a version, a player count or a run-state does not, and a remembered
/// reading offered as current is a fabricated status. This is the same reason
/// <see cref="Conversation.ModelContextProjection"/> replays a past tool call without its output.
/// </para>
/// </summary>
/// <param name="Key">
/// The stable slug this memory is filed under, lowercase <c>[a-z0-9-]</c>. It is the whole update
/// mechanism: writing the same key again supersedes what stood there, so a memory is revised by
/// rewriting it rather than by an edit verb the store would have to reconcile.
/// </param>
/// <param name="Summary">
/// The one line that is injected into every turn's system prompt. It carries the whole cost of the
/// feature's context budget, so it states the fact rather than announcing that one exists.
/// </param>
/// <param name="Body">The whole of what was kept: a note's detail, or what a person shared. Read on demand through
/// <c>recall</c>, never injected, and as long as it needs to be.</param>
/// <param name="WrittenAt">
/// When it was written. Shown wherever the memory is — a remembered claim that turns out to be stale
/// is at least visibly dated, which is the only honest thing available given nothing can re-measure a
/// preference.
/// </param>
/// <param name="Origin">
/// The conversation it was written or kept in, or <c>null</c> when it came from none (a person entering one by hand). Provenance only: it answers "where did it learn that" for a surface showing
/// the memory, and nothing resolves a person from it.
/// </param>
/// <param name="Source">
/// The message or tool result the line came from; null on a line written by hand, and on one written before lines
/// named their source.
/// </param>
/// <param name="Plugin">The agent that wrote it; an agent reads and writes only its own memory.</param>
/// <param name="Until">
/// The last day the entry holds, or <c>null</c> when it holds until it is forgotten. Past it the entry is expired: it is
/// never removed for that, it leaves the block every turn reads, and wherever it is read it says it has expired.
/// </param>
/// <param name="Files">The files kept with the entry, whose bytes the store reads by id; null or empty when it has none.</param>
/// <param name="Hash">
/// What the entry holds, hashed (its body and its files' bytes), so the same thing shared again is found rather than kept
/// twice; null on a line the model saved.
/// </param>
/// <param name="ReadAt">
/// When the model read the entry's pictures into its body and summary; null while it has not, or when it has none.
/// </param>
/// <param name="Always">
/// Whether every turn reads it in the memory block. An entry that is not is found by <c>recall</c> when a request
/// needs it: what a person shares is one, so the block stays the short facts that bear on most requests.
/// </param>
/// <remarks>
/// A <see cref="Private"/> entry keeps its summary in clear and its text and files sealed by the device that wrote it:
/// <see cref="Body"/> is empty, <see cref="Sealed"/> holds the sealed text, and the files' bytes are sealed bytes. The
/// store never holds the key, so only that device opens it.
/// </remarks>
public sealed record MemoryRecord(
    string Key,
    string Summary,
    string Body,
    DateTimeOffset WrittenAt,
    string? Origin,
    string Plugin,
    MemorySource? Source = null,
    DateOnly? Until = null,
    bool Always = true,
    IReadOnlyList<MemoryFile>? Files = null,
    string? Hash = null,
    DateTimeOffset? ReadAt = null)
{
    /// <summary>
    /// Whether the person kept it from <see cref="Origin"/> with Remember, rather than the assistant saving it there.
    /// </summary>
    public bool Kept { get; init; }

    /// <summary>Whether the entry's text and files are sealed by the device that wrote it; its summary alone is in clear.</summary>
    public bool Private { get; init; }

    /// <summary>A private entry's text, sealed by its device; null on an entry that is not private, or one with no text.</summary>
    public byte[]? Sealed { get; init; }

    /// <summary>
    /// The day a reading of the entry's pictures found something happens on, proposed to the person as <see cref="Until"/>
    /// with a reminder the day before; null when nothing waits on their answer.
    /// </summary>
    public DateOnly? ProposedDay { get; init; }

    /// <summary>
    /// Whether the entry is a page: one thing the person owns or was sent, that the assistant adds papers and words to over the
    /// years. What it says is only added to, each addition under its day, and so is the reading of each of its pictures, where a
    /// reading of any other entry replaces its text.
    /// </summary>
    public bool Page { get; init; }

    /// <summary>The entry's pictures that no reading has turned into text; none for a private entry, whose pictures are sealed.</summary>
    public IReadOnlyList<MemoryFile> UnreadPictures =>
        Private || (!Page && ReadAt is not null)
            ? []
            : [.. (Files ?? []).Where(f => f.IsPicture && (!Page || f.ReadAt is null))];

    /// <summary>
    /// What makes the entry a section of an agent's knowledge; null on an entry of a person's memory. A knowledge entry
    /// is written with <see cref="Always"/> false, no files and no last day.
    /// </summary>
    public KnowledgeInfo? Knowledge { get; init; }

    /// <summary>Whether the entry's last day is before <paramref name="today"/>.</summary>
    public bool ExpiredOn(DateOnly today) => Until is { } until && until < today;
}
