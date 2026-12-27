namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// What the scheduler needs to know about the inference server it fronts: how many requests it can
/// serve at once, and whether it has restarted since the scheduler last looked. A restart empties
/// every slot's cache, so the scheduler warms the prompt families again.
/// </summary>
public interface IBackendTopology
{
    /// <summary>
    /// The server's slot count as last read; 0 when the server has no slots (Ollama) or has not
    /// answered yet.
    /// </summary>
    int Slots { get; }

    /// <summary>
    /// When the server last answered a look at it; null until it has. <see cref="Slots"/> and the
    /// window are measured only from then on. A topology that never looks (Ollama's) stays null.
    /// </summary>
    DateTimeOffset? LastReadAt => null;

    /// <summary>
    /// Whether the last look at the server went unanswered: it is starting, loading its model, or gone. A topology that
    /// never looks says false.
    /// </summary>
    bool Unanswered => false;

    /// <summary>Counts the restarts seen. A change since the caller last read it means the server restarted.</summary>
    long Epoch { get; }

    /// <summary>When the last restart was seen; null until one has been.</summary>
    DateTimeOffset? LastRestartSeen { get; }

    /// <summary>
    /// Asks the server about itself when the last answer is stale, or at once when
    /// <paramref name="force"/> is set. A server that cannot be asked leaves the last answer standing;
    /// only cancellation throws.
    /// </summary>
    Task RefreshAsync(bool force, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the topology a request could not reach the server, so the next refresh asks at once
    /// rather than waiting out the interval. A server that answers again afterwards has restarted.
    /// </summary>
    void ReportUnreachable();
}
