namespace TheKrystalShip.Agent.Memory;

/// <summary>
/// Ambient, per-turn record of <b>whose</b> memory this turn may read and write.
/// </summary>
/// <remarks>
/// <para>
/// The owner is known when the turn starts and needed deep inside tool dispatch, with nothing between
/// the two to thread it through. Backed by an <see cref="AsyncLocal{T}"/>, so concurrent turns stay
/// isolated.
/// </para>
/// <para>
/// <b>Open this in the yield-free flow the dispatcher runs on</b>, never in an async iterator above
/// it. An iterator's yields drop the ambient value, so a scope opened there is gone by the first tool
/// call.
/// </para>
/// <para>
/// <b>The owner is derived from the conversation, never from the model.</b> It is deliberately not
/// a tool argument: an owner key the model could name is one it could get wrong, and getting it wrong
/// means writing into somebody else's memory. Outside a turn — or on a turn whose conversation resolved
/// to nothing — this is null and every memory tool refuses.
/// </para>
/// </remarks>
public static class MemoryOwner
{
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>
    /// The owner key this turn's memory tools act on, or <see langword="null"/> when there is none —
    /// which the tools report as a refusal rather than falling back to a shared namespace.
    /// </summary>
    public static string? Key => string.IsNullOrEmpty(Current.Value) ? null : Current.Value;

    /// <summary>Opens a scope for one turn. Dispose to clear it.</summary>
    public static IDisposable BeginTurn(string? ownerKey)
    {
        Current.Value = ownerKey;
        return new Turn();
    }

    private sealed class Turn : IDisposable
    {
        public void Dispose() => Current.Value = null;
    }
}
