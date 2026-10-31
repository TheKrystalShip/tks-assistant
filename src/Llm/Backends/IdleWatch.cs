namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Cancels an operation that has received nothing for a while. The token it hands out is cancelled
/// when the caller's is, or when <see cref="Arm()"/> was called and the idle period passed without
/// another call: a stream that keeps producing tokens re-arms on every line and so never times out,
/// while one that stalls does after the period alone.
/// </summary>
internal sealed class IdleWatch : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _idle;
    private readonly CancellationToken _caller;

    public IdleWatch(TimeSpan idle, CancellationToken caller)
    {
        _idle = idle;
        _caller = caller;
        _source = CancellationTokenSource.CreateLinkedTokenSource(caller);
    }

    public CancellationToken Token => _source.Token;

    /// <summary>Starts the idle period over.</summary>
    public void Arm() => _source.CancelAfter(_idle);

    /// <summary>Starts an idle period of <paramref name="period"/> instead of the watch's own.</summary>
    public void Arm(TimeSpan period) => _source.CancelAfter(period);

    /// <summary>
    /// Stops the clock, for the time the data received is being handled and nothing is awaited from the
    /// server.
    /// </summary>
    public void Disarm() => _source.CancelAfter(Timeout.InfiniteTimeSpan);

    /// <summary>True when the idle period ended the operation, as opposed to the caller cancelling it.</summary>
    public bool Stalled => _source.IsCancellationRequested && !_caller.IsCancellationRequested;

    public void Dispose() => _source.Dispose();
}
