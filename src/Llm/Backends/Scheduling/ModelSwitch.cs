using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>Has the model server hold one model in another's place.</summary>
public interface IModelLoader
{
    /// <summary>Loads <paramref name="model"/>, for which the one that is loaded goes. False when it did not start.</summary>
    Task<bool> LoadAsync(string model, CancellationToken cancellationToken);
}

/// <summary>
/// Puts the model a turn is answered by in use, on a server that holds one at a time. It stands before the server's own
/// presence (<see cref="IBackendPresence"/>): while one model takes another's place the server is away, for everybody.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is asked of the server while it changes.</b> A change waits until no turn holds the model in use and no request is
/// being answered, since a request that names the model that left would have the server load it again.
/// </para>
/// <para>
/// <b>Turns for different models take turns,</b> in the order they came. Once one waits for another model, a later turn for the
/// one in use waits behind it. Two do not: a sub-agent's, which its parent waits for, and one that comes back from waiting for a person
/// (<see cref="IModelHold.StepAside"/>).
/// </para>
/// <para>
/// <b>Work that belongs to no turn</b> (a memory review, a compaction) runs on the model in use.
/// </para>
/// <para>
/// <b>A server that was stopped and started</b> holds the model it loads by itself, which is the one conversations begin with.
/// </para>
/// </remarks>
public sealed class ModelSwitch : IBackendPresence
{
    // Loading takes seconds from memory, and longer from a disk that is busy.
    internal static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(2);

    private readonly IBackendPresence _server;
    private readonly IModelLoader _loader;
    private readonly ModelProfileSource _models;
    private readonly TimeProvider _clock;
    private readonly ILogger<ModelSwitch> _logger;

    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _waiting = new();
    private int _turns;
    private int _requests;
    private TaskCompletionSource? _changing;
    private DateTimeOffset? _changedAt;
    private DateTimeOffset? _seenBack;

    public ModelSwitch(IBackendPresence server, IModelLoader loader, ModelProfileSource models, ILogger<ModelSwitch> logger, TimeProvider? clock = null)
    {
        _server = server;
        _loader = loader;
        _models = models;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _seenBack = server.CameBackAt;
        _server.Returned += () => Returned?.Invoke();
    }

    private sealed class Waiter(ServedModel model)
    {
        public ServedModel Model { get; } = model;

        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <inheritdoc/>
    public bool Present
    {
        get
        {
            lock (_gate)
                return _changing is null && _server.Present;
        }
    }

    /// <inheritdoc/>
    public DateTimeOffset? CameBackAt
    {
        get
        {
            lock (_gate)
                return _server.CameBackAt is { } back && !(_changedAt > back) ? back : _changedAt;
        }
    }

    /// <inheritdoc/>
    public event Action? Quiet
    {
        add => _server.Quiet += value;
        remove => _server.Quiet -= value;
    }

    /// <inheritdoc/>
    public event Action? Returned;

    // ---- requests ------------------------------------------------------------------------------

    /// <inheritdoc/>
    public IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (_changing is not null || _server.TryEnter() is not { } held)
                return null;
            NoteReturn();
            _requests++;
            return new Asked(this, held);
        }
    }

    /// <inheritdoc/>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task change;
            lock (_gate)
            {
                if (_changing is null)
                {
                    _requests++;
                    break;
                }

                change = _changing.Task;
            }

            await change.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var held = await _server.EnterAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
                NoteReturn();
            return new Asked(this, held);
        }
        catch
        {
            Answered();
            throw;
        }
    }

    private void Answered()
    {
        lock (_gate)
        {
            _requests--;
            Next();
        }
    }

    private sealed class Asked(ModelSwitch owner, IDisposable server) : IDisposable
    {
        private int _over;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) != 0)
                return;
            server.Dispose();
            owner.Answered();
        }
    }

    // ---- turns ---------------------------------------------------------------------------------

    /// <inheritdoc/>
    public async Task<IDisposable> AttendAsync(bool used, CancellationToken cancellationToken = default) =>
        await AttendAsync(used, null, joins: false, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<IModelHold> AttendAsync(bool used, string? model, bool joins, CancellationToken cancellationToken = default)
    {
        var server = await _server.AttendAsync(used, cancellationToken).ConfigureAwait(false);
        try
        {
            var wanted = _models.Find(model);
            await TakeAsync(wanted, joins, cancellationToken).ConfigureAwait(false);
            return new Hold(this, server, wanted);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    // Returns once the model is in use and counted as held.
    private async Task TakeAsync(ServedModel model, bool first, CancellationToken cancellationToken)
    {
        Waiter waiter;
        lock (_gate)
        {
            NoteReturn();
            if (_changing is null && model == _models.Current && (first || _waiting.Count == 0))
            {
                _turns++;
                return;
            }

            waiter = new Waiter(model);
            if (first)
                _waiting.AddFirst(waiter);
            else
                _waiting.AddLast(waiter);
            Next();
        }

        await using var cancelled = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (_waiting.Remove(waiter))
                {
                    waiter.Admitted.TrySetCanceled(cancellationToken);
                    Next();
                }
            }
        });
        await waiter.Admitted.Task.ConfigureAwait(false);
    }

    private void Release()
    {
        lock (_gate)
        {
            _turns--;
            Next();
        }
    }

    private sealed class Hold(ModelSwitch owner, IDisposable server, ServedModel model) : IModelHold
    {
        private readonly Lock _gate = new();
        private int _aside;
        private bool _holds = true;
        private bool _over;

        public void StepAside()
        {
            lock (_gate)
            {
                if (_aside++ > 0 || !_holds)
                    return;
                _holds = false;
            }

            owner.Release();
        }

        public async Task ReturnAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (--_aside > 0 || _over)
                    return;
            }

            await owner.TakeAsync(model, first: true, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_over)
                {
                    _holds = true;
                    return;
                }
            }

            owner.Release();
        }

        public void Dispose()
        {
            bool held;
            lock (_gate)
            {
                if (_over)
                    return;
                _over = true;
                held = _holds;
            }

            if (held)
                owner.Release();
            server.Dispose();
        }
    }

    // ---- changing ------------------------------------------------------------------------------

    // The server was stopped and is back, with the model it loads by itself. Nothing was held meanwhile. Under the gate.
    private void NoteReturn()
    {
        if (_server.CameBackAt is not { } back || back == _seenBack || !_server.Present)
            return;
        _seenBack = back;
        _models.Use(_models.Default);
    }

    // Lets in who waits for the model in use, and changes it for the next once nothing is asked of it. Under the gate.
    private void Next()
    {
        if (_changing is not null)
            return;

        while (_waiting.First is { } next && next.Value.Model == _models.Current)
        {
            _waiting.RemoveFirst();
            _turns++;
            next.Value.Admitted.TrySetResult();
        }

        if (_waiting.First is not { } other || _turns > 0 || _requests > 0)
            return;
        _changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Kept by the change itself, since whoever asked for it may leave before it is over.
        var server = _server.TryEnter();
        var (from, to) = (_models.Current, other.Value.Model);
        _ = Task.Run(() => ChangeAsync(from, to, server));
    }

    private async Task ChangeAsync(ServedModel from, ServedModel to, IDisposable? server)
    {
        var began = _clock.GetTimestamp();
        var loaded = await LoadAsync(to).ConfigureAwait(false);
        if (loaded)
            _logger.LogInformation("{Model} took the place of {Other} in {Seconds:F1} s", to.Name, from.Name, _clock.GetElapsedTime(began).TotalSeconds);
        else
            await LoadAsync(from).ConfigureAwait(false);

        TaskCompletionSource changed;
        lock (_gate)
        {
            changed = _changing!;
            _changing = null;
            _changedAt = _clock.GetUtcNow();
            if (loaded)
                _models.Use(to);
            else
                Refuse(to);
            server?.Dispose();
            Next();
        }

        changed.SetResult();
        Returned?.Invoke();
    }

    private void Refuse(ServedModel model)
    {
        for (var node = _waiting.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Model == model)
            {
                _waiting.Remove(node);
                node.Value.Admitted.TrySetException(new BackendAwayException($"{model.Name} did not start. Try again, or pick another model."));
            }

            node = next;
        }
    }

    private async Task<bool> LoadAsync(ServedModel model)
    {
        using var late = new CancellationTokenSource(LoadTimeout, _clock);
        try
        {
            if (await _loader.LoadAsync(model.Id!, late.Token).ConfigureAwait(false))
                return true;
            _logger.LogError("The model server did not load {Model}", model.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading {Model} failed", model.Id);
        }

        return false;
    }
}
