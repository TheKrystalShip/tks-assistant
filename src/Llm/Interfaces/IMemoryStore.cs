using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Durable memory: what the assistant was told, saved or handed, read back in later conversations.
/// Distinct from <see cref="IConversationStore"/>, which is the transcript of one conversation and
/// ends where that conversation does: a memory is keyed to a <b>person</b>, so it crosses every chat
/// that person holds and reaches nobody else's.
/// <para>
/// A person is an opaque subject string the caller supplies (the identity its sign-in established);
/// the store neither parses nor verifies it. Memory is per agent: an entry is filed under the person, the
/// agent that wrote it (<see cref="MemoryRecord.Plugin"/>) and its key, so two agents may hold the same key
/// without either seeing the other.
/// </para>
/// <para>
/// Nothing caps how many entries a person holds or how long one is: what a person hands over is kept whole, and the
/// block every turn reads takes a share of the window, the rest being found by searching it (<see cref="IMemoryFinder"/>).
/// </para>
/// <para>
/// Rewriting an entry keeps what it said before; forgetting one erases what it ever said, keeping only that its key
/// was forgotten and when, since what a person asks to be forgotten must not stay in a log.
/// </para>
/// <para>
/// Every method takes the person as its first argument and none of them derives one. The caller
/// resolves it from the identity the turn runs for, which is server-derived: a subject that
/// arrived from a client or from a model's tool arguments would let one person write into another's
/// memory.
/// </para>
/// </summary>
public interface IMemoryStore
{
    /// <summary>
    /// Every memory standing for <paramref name="person"/> under <paramref name="agent"/>, most recently written first. Forgotten
    /// ones are absent, and a rewritten one appears once, carrying what it says now. Empty for a
    /// person who has never had anything written down — which is not an error, it is a new person.
    /// </summary>
    Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, string agent, CancellationToken cancellationToken = default);

    /// <summary>
    /// The memory <paramref name="agent"/> filed under <paramref name="key"/>, or <see langword="null"/> when nothing stands
    /// there — never written, or forgotten since.
    /// </summary>
    Task<MemoryRecord?> GetAsync(string person, string agent, string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="memory"/> down for <paramref name="person"/>, superseding whatever stood
    /// under its key for the agent <see cref="MemoryRecord.Plugin"/> names. Returns <see langword="false"/> only when
    /// the person or the key is empty, which files nothing. A <see cref="MemoryRecord.Private"/> write keeps its sealed text
    /// and erases every earlier text of the key, as forgetting does, so the log holds nothing of it in clear but the summary.
    /// </summary>
    Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="memory"/> as <see cref="WriteAsync"/> does, with <paramref name="files"/> as the entry's files
    /// in place of any it had: each the bytes of the <see cref="MemoryRecord.Files"/> entry of the same id. A write through
    /// <see cref="WriteAsync"/> of an entry with no <see cref="MemoryRecord.Files"/> keeps the files it had.
    /// </summary>
    Task<bool> WriteWithFilesAsync(
        string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken = default);

    /// <summary>The bytes of the file <paramref name="fileId"/> of an entry that stands; null when there is none.</summary>
    Task<byte[]?> ReadFileAsync(string person, string agent, string key, string fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the memory <paramref name="agent"/> filed under <paramref name="key"/>: every text it was ever written with
    /// is erased, from the log and from the index, and a tombstone records that the key was forgotten. Returns
    /// <see langword="false"/> when nothing stood there, so the caller can say which keys do exist instead of reporting a
    /// success that changed nothing. <paramref name="asked"/> is where it was asked for, when the act was one of a conversation.
    /// </summary>
    Task<bool> ForgetAsync(string person, string agent, string key, MemoryOrigin? asked = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes out an entry that no longer holds, when nobody asked for it: erased as <see cref="ForgetAsync"/> erases it, but what was said
    /// of it in the conversations is not told to go (<see cref="IMemoryIndex.Left"/>). A store that does not tell the two apart forgets it.
    /// </summary>
    Task<bool> TidyAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        ForgetAsync(person, agent, key, null, cancellationToken);

    /// <summary>
    /// Forgets the entries that were taken out with nobody asking (<see cref="TidyAsync"/>) and held <paramref name="words"/>: the person asks
    /// for something the memory holds no more, and what was said of it goes now. Answers the lines it knew. A store that forgets what it tidies
    /// has none.
    /// </summary>
    Task<IReadOnlyList<ReviewedMemory>> ForgetTidiedAsync(string person, string agent, string words, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReviewedMemory>>([]);

    /// <summary>Every person and agent that has written a memory, each pair once: whose memory a host's sweep visits.</summary>
    Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default);

    /// <summary>How many memories stand for <paramref name="person"/> under <paramref name="agent"/>: what a surface shows
    /// without loading them.</summary>
    Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default);
}
