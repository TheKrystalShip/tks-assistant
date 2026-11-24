using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The fields of a person's profile that hold something: what the person set about themselves, which every
/// plugin's turns read. Keyed to a person, as memory is, and shared by every plugin; each entry records the
/// plugin that wrote it.
/// <para>
/// Append-only and resolved latest-wins per key, as the memory store is: a field rewritten appends and a
/// field cleared appends, so the log keeps what each said before.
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
}
