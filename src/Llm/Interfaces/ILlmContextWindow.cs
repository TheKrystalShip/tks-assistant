namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The tokens one request to the model has. Token usage is reported against it and compaction decides
/// from it, so it must be the window the server actually gives a request, not the one it was asked for.
/// </summary>
public interface ILlmContextWindow
{
    /// <summary>
    /// The window one request has, as best known now. A server that cannot be asked leaves the best
    /// known answer standing rather than failing; only cancellation throws.
    /// </summary>
    Task<int> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>The last value <see cref="GetAsync"/> answered, without asking anything.</summary>
    int Current { get; }
}
