namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Whether the model server is there to be asked. A host may stop it while nobody uses the assistant, so that other work
/// has the graphics card; this brings it back for whoever needs it, and keeps it while they do.
/// </summary>
/// <remarks>
/// While the server is away nothing asks it anything: what it last said of itself stands, a request brings it back
/// (<see cref="EnterAsync"/>), and work that can wait does (<see cref="TryEnter"/>).
/// </remarks>
public interface IBackendPresence
{
    /// <summary>Whether the server is loaded and stays so for now. False from the moment it is being stopped until it answers again.</summary>
    bool Present { get; }

    /// <summary>When the server last came back, with every slot empty; null when it has not been away.</summary>
    DateTimeOffset? CameBackAt { get; }

    /// <summary>
    /// Raised when the server has come back and no turn runs, so its slots can be warmed without standing in anyone's way.
    /// </summary>
    event Action? Quiet;

    /// <summary>Raised when the server is back, so that what waited for it can start.</summary>
    event Action? Returned;

    /// <summary>
    /// Brings the server back when it is away and keeps it until the answer is disposed. Throws
    /// <see cref="BackendAwayException"/> when it cannot be brought back.
    /// </summary>
    Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default);

    /// <summary>Keeps the server until the answer is disposed when it is there; null when it is away, which it then stays.</summary>
    IDisposable? TryEnter();

    /// <summary>
    /// <see cref="EnterAsync"/> for a whole turn: the assistant counts as in use until the answer is disposed and, when
    /// <paramref name="used"/>, for a while after it. A turn a person started is use; one nobody started keeps the server no
    /// longer than it runs. <paramref name="preparing"/> runs once, before the wait, when the server has to be brought back.
    /// </summary>
    Task<IDisposable> AttendAsync(bool used, Action? preparing = null, CancellationToken cancellationToken = default);
}

/// <summary>A model server that is never stopped.</summary>
public sealed class AlwaysPresent : IBackendPresence
{
    /// <summary>The one instance.</summary>
    public static readonly AlwaysPresent Instance = new();

    private static readonly IDisposable Nothing = new Held();

    /// <inheritdoc/>
    public bool Present => true;

    /// <inheritdoc/>
    public DateTimeOffset? CameBackAt => null;

    /// <inheritdoc/>
    public event Action? Quiet { add { } remove { } }

    /// <inheritdoc/>
    public event Action? Returned { add { } remove { } }

    /// <inheritdoc/>
    public Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default) => Task.FromResult(Nothing);

    /// <inheritdoc/>
    public IDisposable? TryEnter() => Nothing;

    /// <inheritdoc/>
    public Task<IDisposable> AttendAsync(bool used, Action? preparing = null, CancellationToken cancellationToken = default) => Task.FromResult(Nothing);

    private sealed class Held : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>The model server is away and could not be brought back. The message is written for the person who reads it.</summary>
public sealed class BackendAwayException(string message = BackendAwayException.UserMessage) : Exception(message)
{
    /// <summary>What a person is told.</summary>
    public const string UserMessage = "The assistant could not get ready: the graphics card is busy with other work. Try again in a moment.";
}
