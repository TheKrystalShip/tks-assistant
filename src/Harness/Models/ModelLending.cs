using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using TheKrystalShip.Gpu;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Models;

/// <summary>Whether and how the language model gives up the graphics card while nobody uses the assistant. Bound from <c>Llm:Lending</c>.</summary>
public sealed class ModelLendingOptions
{
    public const string Section = "Llm:Lending";

    /// <summary>
    /// The model server's systemd unit on this host, which the harness stops and starts. Empty, and the model is never lent.
    /// </summary>
    public string Unit { get; set; } = "";

    /// <summary>The card's broker (tks-gpu), which asks for the card and gives it back.</summary>
    public string SocketPath { get; set; } = "/run/tks-gpu/gpu.sock";

    /// <summary>The broker's name for the language model, declared there with the policy <c>Lending</c>.</summary>
    public string Tenant { get; set; } = "model-server";

    /// <summary>How long after a turn a person started ends the assistant still counts as in use.</summary>
    public TimeSpan IdleAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a turn waits for the model to come back before it ends with an error: the work in progress on the card, and
    /// the load.
    /// </summary>
    public TimeSpan ReturnTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after the turn that waited for the model the other slots are warmed. The person's next message comes soon
    /// after the first, and a prompt being read beside it holds it up by seconds.
    /// </summary>
    public TimeSpan WarmAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>What is wrong with these settings; null when they can be served.</summary>
    public string? Problem =>
        IdleAfter < TimeSpan.Zero ? "Llm:Lending:IdleAfter cannot be negative"
        : WarmAfter < TimeSpan.Zero ? "Llm:Lending:WarmAfter cannot be negative"
        : ReturnTimeout <= TimeSpan.Zero ? "Llm:Lending:ReturnTimeout must be positive"
        : string.IsNullOrWhiteSpace(Tenant) || string.IsNullOrWhiteSpace(SocketPath) ? "Llm:Lending needs a Tenant and a SocketPath"
        : null;
}

/// <summary>
/// The language model as the card's lending tenant: it gives the card up when the broker asks and nobody uses the
/// assistant, by stopping the model server, and brings it back for a turn, a voice session or any other request.
/// </summary>
/// <remarks>
/// <para>
/// <b>In use</b> means a turn running, a voice session open, a turn a person started that ended
/// within <see cref="ModelLendingOptions.IdleAfter"/>, or any request being answered, another program's included. A turn
/// counts from before it waits for the model, so the broker is refused from that moment. A turn nobody started counts while it
/// runs and no longer.
/// </para>
/// <para>
/// <b>One lock decides.</b> Whether the server is there, how many hold it and whether it may go are read and changed
/// together, so nothing is let in while the server is being stopped. Bringing it back is one task that everyone who needs it
/// waits on: a turn that is cancelled leaves it running for the next.
/// </para>
/// <para>
/// <b>A harness that starts brings the model back.</b> A server found stopped was lent, or left stopped, by the harness before
/// this one. The time of the last turn is not known then, so the start counts as one.
/// </para>
/// </remarks>
internal sealed class ModelLending : IBackendPresence, IHostedService, IAsyncDisposable
{
    private enum Place
    {
        Here,
        Leaving,
        Away,
    }

    private readonly ModelLendingOptions _options;
    private readonly IGpuLender _lender;
    private readonly IModelUnit _unit;
    private readonly Func<CancellationToken, Task<bool?>> _busy;
    private readonly VoiceSessions _voice;
    private readonly TimeProvider _clock;
    private readonly ILogger<ModelLending> _logger;
    private readonly CancellationTokenSource _stopping = new();

    private readonly Lock _gate = new();
    private Place _place = Place.Here;
    private int _requests;
    private int _turns;
    private DateTimeOffset _lastUsed;
    private DateTimeOffset? _cameBackAt;
    private bool _cold;
    private Task? _comingBack;
    private Task _leaving = Task.CompletedTask;

    public ModelLending(
        ModelLendingOptions options, IGpuLender lender, IModelUnit unit, Func<CancellationToken, Task<bool?>> busy, VoiceSessions voice,
        TimeProvider clock, ILogger<ModelLending> logger)
    {
        _options = options;
        _lender = lender;
        _unit = unit;
        _busy = busy;
        _voice = voice;
        _clock = clock;
        _logger = logger;
        _lastUsed = clock.GetUtcNow();
    }

    public bool Present
    {
        get { lock (_gate) return _place == Place.Here; }
    }

    public DateTimeOffset? CameBackAt
    {
        get { lock (_gate) return _cameBackAt; }
    }

    public event Action? Quiet;

    public event Action? Returned;

    // ---- the service ---------------------------------------------------------------------------

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var runs = await _unit.RunsAsync(cancellationToken);
        lock (_gate)
        {
            _place = runs ? Place.Here : Place.Away;
            _lastUsed = _clock.GetUtcNow();
        }

        _lender.Yielding = LeaveAsync;
        _lender.Returned = _ => ComeBack();
        _voice.Published += OnVoice;
        _lender.Start(lent: !runs);
        _logger.LogInformation(
            "The language model lends the card when nobody has used the assistant for {IdleAfter}; its server is {State}",
            _options.IdleAfter, runs ? "there" : "stopped, and is brought back");
        if (!runs)
            _ = ComeBack();
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await DisposeAsync();

    /// <summary>Leaves the server as it is. It may be lent, and the harness that starts next brings it back.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stopping.IsCancellationRequested)
            return;
        _voice.Published -= OnVoice;
        await _stopping.CancelAsync();
        await _lender.DisposeAsync();
    }

    // A person who opened a voice session is about to speak.
    private void OnVoice(string plugin, string subject, Agent.Contracts.HarnessFrame frame)
    {
        if (frame is Agent.Contracts.VoiceOpenedEvent && !Present)
            _ = ComeBack();
    }

    // ---- being used ----------------------------------------------------------------------------

    public IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (_place != Place.Here)
                return null;
            _requests++;
            return new Held(this, turn: false, used: false);
        }
    }

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (TryEnter() is { } held)
                return held;
            await WaitForReturnAsync(cancellationToken);
        }
    }

    public async Task<IDisposable> AttendAsync(bool used, Action? preparing = null, CancellationToken cancellationToken = default)
    {
        bool here;
        lock (_gate)
        {
            _turns++;
            here = _place == Place.Here;
        }

        var held = new Held(this, turn: true, used);
        if (here)
            return held;

        try
        {
            preparing?.Invoke();
            // Counted already, so once it is back it stays.
            while (!Present)
                await WaitForReturnAsync(cancellationToken);
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private async Task WaitForReturnAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ComeBack().WaitAsync(_options.ReturnTimeout, _clock, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The model did not come back within {Timeout}", _options.ReturnTimeout);
            throw new BackendAwayException();
        }

        if (!Present)
            throw new BackendAwayException("The assistant could not get ready: its model did not start. Try again in a moment.");
    }

    private sealed class Held(ModelLending owner, bool turn, bool used) : IDisposable
    {
        private int _over;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) == 0)
                owner.Leave(turn, used);
        }
    }

    private void Leave(bool turn, bool used)
    {
        lock (_gate)
        {
            if (turn)
            {
                _turns--;
                if (used)
                    _lastUsed = _clock.GetUtcNow();
            }
            else
            {
                _requests--;
            }
        }

        if (turn)
            _ = SayQuietAsync(_options.WarmAfter);
    }

    private async Task SayQuietAsync(TimeSpan after)
    {
        lock (_gate)
        {
            if (!_cold || _turns > 0)
                return;
        }

        try
        {
            await Task.Delay(after, _clock, _stopping.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        SayQuiet(after);
    }

    // Tells once per return, when no turn runs and none has for a while, that the empty slots may be warmed.
    private void SayQuiet(TimeSpan after)
    {
        lock (_gate)
        {
            if (!_cold || _turns > 0 || _place != Place.Here || _clock.GetUtcNow() - _lastUsed < after)
                return;
            _cold = false;
        }

        Quiet?.Invoke();
    }

    // Under the lock, but for the voice sessions, which have one of their own and never call back here under it.
    private bool InUse =>
        _requests > 0 || _turns > 0 || _clock.GetUtcNow() - _lastUsed < _options.IdleAfter || _voice.AnyOpen;

    // ---- leaving and coming back ---------------------------------------------------------------

    // The broker asks for the card: true once the server's process has ended.
    private async Task<bool> LeaveAsync(string reason, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_place == Place.Away)
                return _comingBack is null;
            if (_place != Place.Here || InUse)
                return false;
        }

        // Another program may be asking the server directly, which only the server knows.
        if (await _busy(cancellationToken) == true)
            return false;

        TaskCompletionSource left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_place != Place.Here || InUse)
                return false;
            _place = Place.Leaving;
            _leaving = left.Task;
        }

        var began = _clock.GetTimestamp();
        var stopped = false;
        try
        {
            stopped = await _unit.StopAsync(cancellationToken) || !await _unit.RunsAsync(cancellationToken);
        }
        finally
        {
            lock (_gate)
                _place = stopped ? Place.Away : Place.Here;
            left.SetResult();
        }

        if (stopped)
            _logger.LogInformation(
                "The card is lent: nobody uses the assistant, and the model server stopped in {Seconds:F1} s", _clock.GetElapsedTime(began).TotalSeconds);
        return stopped;
    }

    // The one return under way, or a new one. It never throws: whoever waits looks whether the server is there.
    private Task ComeBack()
    {
        lock (_gate)
        {
            if (_place == Place.Here)
                return Task.CompletedTask;
            return _comingBack ??= Task.Run(ComeBackAsync);
        }
    }

    private async Task ComeBackAsync()
    {
        var back = false;
        try
        {
            Task leaving;
            lock (_gate)
                leaving = _leaving;
            await leaving;

            if (Present)
                return;

            var asked = _clock.GetTimestamp();
            await _lender.ReclaimAsync(_stopping.Token);
            var waited = _clock.GetElapsedTime(asked);

            var began = _clock.GetTimestamp();
            back = await _unit.StartAsync(_stopping.Token);
            if (back)
                _logger.LogInformation(
                    "The model server is back: {Waited:F1} s for the card, {Load:F1} s to load",
                    waited.TotalSeconds, _clock.GetElapsedTime(began).TotalSeconds);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bringing the model server back failed");
        }
        finally
        {
            lock (_gate)
            {
                _comingBack = null;
                if (back)
                {
                    _place = Place.Here;
                    _cameBackAt = _clock.GetUtcNow();
                    _cold = true;
                }
            }
        }

        if (back)
            Returned?.Invoke();
        SayQuiet(TimeSpan.Zero);
    }
}
