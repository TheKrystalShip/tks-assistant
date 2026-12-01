using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Durable memory: what the assistant wrote down in one conversation and reads back in later ones.
/// Distinct from <see cref="IConversationStore"/>, which is the transcript of one conversation and
/// ends where that conversation does — a memory is keyed to a <b>person</b>, so it crosses every chat
/// that person holds and reaches nobody else's.
/// <para>
/// A person is an opaque subject string the caller supplies (the identity its sign-in established);
/// the store neither parses nor verifies it. Memory is per agent: a memory is filed under the person, the
/// agent that wrote it (<see cref="MemoryRecord.Plugin"/>) and its key, so two agents may hold the same key
/// without either seeing the other, and each agent's lines are counted against its own cap.
/// </para>
/// <para>
/// Append-only, resolved latest-wins per key — the same shape as the conversation store's tombstone,
/// verdict and preference entries. Rewriting a memory appends; forgetting one appends. Nothing is
/// ever updated or deleted in place, so the log keeps the fact that a memory changed and what it
/// used to say.
/// </para>
/// <para>
/// Every method takes the person as its first argument and none of them derives one. The caller
/// resolves it from the identity the turn runs for, which is server-derived — a subject that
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
    /// under its key for the agent <see cref="MemoryRecord.Plugin"/> names. Returns
    /// <see langword="false"/> when the person already holds
    /// <see cref="Conversation.MemoryOptions.MaxPerOwner"/> memories of that agent and this key is a new one — the
    /// caller reports that as a refusal naming the cap, because silently evicting the oldest would
    /// discard something a person asked to be kept.
    /// <para>
    /// Rewriting a key that already stands always succeeds, cap or no cap: it adds nothing to the count, and refusing it would leave a person at the cap unable to
    /// correct a memory that is wrong.
    /// </para>
    /// </summary>
    Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the memory <paramref name="agent"/> filed under <paramref name="key"/>, by appending a tombstone rather than removing
    /// anything. Returns <see langword="false"/> when nothing stood there, so the caller can say which
    /// keys do exist instead of reporting a success that changed nothing.
    /// </summary>
    Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default);

    /// <summary>How many memories stand for <paramref name="person"/> under <paramref name="agent"/> — the cap check, and what a
    /// surface shows without loading them.</summary>
    Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default);
}
