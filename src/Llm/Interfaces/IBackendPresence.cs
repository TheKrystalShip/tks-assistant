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
    /// longer than it runs.
    /// </summary>
    Task<IDisposable> AttendAsync(bool used, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same for a turn that is answered by <paramref name="model"/>, which is in use until the answer is disposed. A turn for
    /// another model waits until nothing is asked of the one in use. One that <paramref name="joins"/> a turn that runs, as a
    /// sub-agent's does, waits behind nobody.
    /// </summary>
    async Task<IModelHold> AttendAsync(bool used, string? model, bool joins, CancellationToken cancellationToken = default) =>
        new PlainHold(await AttendAsync(used, cancellationToken).ConfigureAwait(false));
}

/// <summary>A turn's hold on the model that answers it.</summary>
public interface IModelHold : IDisposable
{
    /// <summary>
    /// The turn waits for a person, who may take long: until <see cref="ReturnAsync"/>, another turn may put its
    /// model in use. Several calls of one turn may each step aside; the turn is aside from the first until the last returns.
    /// </summary>
    void StepAside();

    /// <summary>Goes on after <see cref="StepAside"/>, once the turn's model is in use.</summary>
    Task ReturnAsync(CancellationToken cancellationToken = default);
}

/// <summary>The hold of a server that has one model.</summary>
internal sealed class PlainHold(IDisposable held) : IModelHold
{
    public void StepAside()
    {
    }

    public Task ReturnAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose() => held.Dispose();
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
    public Task<IDisposable> AttendAsync(bool used, CancellationToken cancellationToken = default) => Task.FromResult(Nothing);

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
