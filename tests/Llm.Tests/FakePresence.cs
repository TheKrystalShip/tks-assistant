using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A model server that is there or away as the test says; a request brings it back at once.</summary>
internal sealed class FakePresence : IBackendPresence
{
    private int _held;

    public bool Present { get; set; } = true;

    public DateTimeOffset? CameBackAt { get; private set; }

    public int Returns { get; private set; }

    /// <summary>How many requests hold it now.</summary>
    public int Held => Volatile.Read(ref _held);

    public event Action? Quiet;

    public event Action? Returned;

    /// <summary>It is back, since <paramref name="at"/>, and nobody is being answered.</summary>
    public void ComeBack(DateTimeOffset at)
    {
        Present = true;
        CameBackAt = at;
        Quiet?.Invoke();
        Returned?.Invoke();
    }

    public Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        if (!Present)
        {
            Present = true;
            Returns++;
        }

        return Task.FromResult(TryEnter()!);
    }

    public IDisposable? TryEnter()
    {
        if (!Present)
            return null;
        Interlocked.Increment(ref _held);
        return new Hold(this);
    }

    public Task<IDisposable> AttendAsync(bool used, Action? preparing = null, CancellationToken cancellationToken = default) => EnterAsync(cancellationToken);

    private sealed class Hold(FakePresence owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner._held);
    }
}
