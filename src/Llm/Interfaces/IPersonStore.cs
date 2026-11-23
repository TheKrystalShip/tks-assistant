using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// What the assistant knows about a person beside its memories: the fields of their profile that hold
/// something, and the situations noted about them. Keyed to a person, as memory is, and shared by every
/// plugin; each entry records the plugin that wrote it.
/// <para>
/// Append-only and resolved latest-wins per key, as the memory store is: a field rewritten appends, a field
/// cleared appends, a situation ended appends, so the log keeps what each said before.
/// </para>
/// <para>
/// Every method takes the person as its first argument and derives none: the caller resolves it from the
/// identity the turn runs for, never from a model's arguments.
/// </para>
/// </summary>
public interface IPersonStore
{
    /// <summary>The fields that hold something for <paramref name="person"/>, in no order the caller relies on.</summary>
    Task<IReadOnlyList<PersonFactRecord>> ListFactsAsync(string person, CancellationToken cancellationToken = default);

    /// <summary>Writes a field, replacing what it held.</summary>
    Task WriteFactAsync(string person, PersonFactRecord fact, CancellationToken cancellationToken = default);

    /// <summary>Clears a field; false when it held nothing.</summary>
    Task<bool> ClearFactAsync(string person, string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// The situations noted for <paramref name="person"/> and not ended, the most recently noted first, those
    /// whose end date has passed included: what holds today is the caller's to judge against its clock.
    /// </summary>
    Task<IReadOnlyList<SituationRecord>> ListSituationsAsync(string person, CancellationToken cancellationToken = default);

    /// <summary>
    /// Notes a situation, replacing one under the same key. False when the person already holds
    /// <see cref="Conversation.PersonOptions.MaxSituations"/> and the key is new: the caller refuses, naming the
    /// cap, since dropping one would forget something that still holds.
    /// </summary>
    Task<bool> WriteSituationAsync(string person, SituationRecord situation, CancellationToken cancellationToken = default);

    /// <summary>Ends a situation and answers it as it stood; null when none stood under the key.</summary>
    Task<SituationRecord?> EndSituationAsync(string person, string key, CancellationToken cancellationToken = default);
}
