using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// What llama-server says about itself in <c>GET /props</c>: the window one request has, how many
/// slots it serves at once, whether its model reads images, and, from the way those answers come and
/// go, whether it restarted.
/// </summary>
/// <remarks>
/// <para>
/// llama-server fixes its context at launch and divides it evenly between its slots, so a request has
/// <c>-c / -np</c> tokens — and a server shared by several assistants may sit on another machine, where
/// a number configured beside each assistant drifts the moment the server's slots change. The server
/// states the per-slot figure in <c>GET /props</c> as <c>default_generation_settings.n_ctx</c> and the
/// slot count as <c>total_slots</c>, so those are what is used.
/// </para>
/// <para>
/// Asked at most once a minute: a restart with another slot count is noticed within that, and a turn
/// costs no extra round trip in between. A request that fails makes the next look immediate. Where the
/// server cannot be asked, the last answer it gave stands, and before it has given one
/// <c>Llm:ContextWindow</c> does.
/// </para>
/// <para>
/// A restart is seen when the server answers again after a look that failed, or answers with another
/// window or slot count than before. A restart that finishes between two looks and changes neither is
/// not seen by a poll alone; the failed request that it caused is what prompts the look that would.
/// </para>
/// <para>
/// A server its host has stopped for a while (<see cref="IBackendPresence"/>) is not asked, and its return is no restart:
/// it is the same server with the same model, so what was measured of it stands.
/// </para>
/// <para>
/// What the server says is kept by the model it says it of, and another model in use (<see cref="ModelProfileSource"/>) is
/// asked about at once. That one took the other's place is no restart.
/// </para>
/// </remarks>
public sealed class LlamaCppContextWindow : ILlmContextWindow, IBackendTopology, IDisposable
{
    private const string PropsPath = "/props";

    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _httpClient;
    private readonly Func<string> _model;
    private readonly int _configured;
    private readonly TimeProvider _time;
    private readonly IBackendPresence _presence;
    private readonly ILogger<LlamaCppContextWindow> _logger;
    private readonly SemaphoreSlim _asking = new(1, 1);

    // By the model they are of.
    private readonly ConcurrentDictionary<string, Served> _served = new(StringComparer.Ordinal);
    private volatile string? _askedOf;
    private DateTimeOffset _askAgainAt = DateTimeOffset.MinValue;
    private volatile bool _failing;
    private volatile bool _askNow;
    private long _epoch;
    private DateTimeOffset? _lastRestart;
    private DateTimeOffset? _lastRead;

    public LlamaCppContextWindow(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppContextWindow> logger,
        IBackendPresence? presence = null,
        ModelProfileSource? model = null)
        : this(options, llamaCppOptions, logger, new HttpClientHandler(), TimeProvider.System, presence, model)
    {
    }

    internal LlamaCppContextWindow(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppContextWindow> logger,
        HttpMessageHandler handler,
        TimeProvider time,
        IBackendPresence? presence = null,
        ModelProfileSource? model = null)
    {
        _presence = presence ?? AlwaysPresent.Instance;
        _model = () => model?.Current.Id ?? options.Value.Model;
        _configured = options.Value.ContextWindow;
        _time = time;
        _logger = logger;
        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.Value.Endpoint),
            Timeout = AskTimeout
        };

        if (!string.IsNullOrWhiteSpace(llamaCppOptions.Value.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", llamaCppOptions.Value.ApiKey);
    }

    // What a request has, how many are served at once and whether pictures are read.
    private sealed record Served(int Window, int Slots, bool Vision);

    private Served? Known => _served.GetValueOrDefault(_model());

    public int Current => Known?.Window ?? _configured;

    public int Slots => Known?.Slots ?? 0;

    /// <summary>
    /// Whether the server said its model reads images (<c>modalities.vision</c>, a vision projector
    /// loaded); false until it has answered.
    /// </summary>
    public bool Vision => Known?.Vision ?? false;

    public long Epoch => Interlocked.Read(ref _epoch);

    public bool Unanswered => _failing;

    public DateTimeOffset? LastRestartSeen => _lastRestart;

    public DateTimeOffset? LastReadAt => _lastRead;

    public async Task<int> GetAsync(CancellationToken cancellationToken = default)
    {
        await RefreshAsync(force: false, cancellationToken).ConfigureAwait(false);
        return Current;
    }

    public void ReportUnreachable() => _askNow = true;

    /// <summary>Whether the server is there to be asked.</summary>
    internal bool Present => _presence.Present;

    /// <summary>Keeps the server, and the model in use, until the answer is disposed; null when the server is away.</summary>
    internal IDisposable? TryEnter() => _presence.TryEnter();

    public async Task RefreshAsync(bool force, CancellationToken cancellationToken = default)
    {
        if (!force && !Due(_time.GetUtcNow()))
            return;
        // Held while it is asked, so that another model does not take this one's place under the question.
        using var here = _presence.TryEnter();
        if (here is null)
            return;

        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have asked while this one waited its turn.
            var now = _time.GetUtcNow();
            if (!force && !Due(now))
                return;
            _askNow = false;

            var model = _model();
            _askedOf = model;
            var answer = await AskAsync(model, cancellationToken).ConfigureAwait(false);
            // Stopped while it was being asked: its silence says nothing.
            if (answer is null && !Present)
                return;
            if (answer is { } props)
            {
                Accept(model, props, now);
                _askAgainAt = now + RefreshAfter;
            }
            else
            {
                if (!_failing)
                    _logger.LogWarning(
                        "Could not read the model server's context window from {Path}; using {Window} tokens until it answers",
                        PropsPath, Current);

                _failing = true;
                _askAgainAt = now + RetryAfter;
            }
        }
        finally
        {
            _asking.Release();
        }
    }

    // The last answer has aged, a request failed since, or it was of another model.
    private bool Due(DateTimeOffset now) => _askNow || now >= _askAgainAt || _askedOf != _model();

    private void Accept(string model, Served props, DateTimeOffset now)
    {
        var before = _served.GetValueOrDefault(model);

        if (props.Window != before?.Window)
        {
            if (props.Window != _configured)
                _logger.LogInformation(
                    "The model server gives a request {Window} tokens; Llm:ContextWindow says {Configured}, and the server's figure is used",
                    props.Window, _configured);
            else
                _logger.LogInformation("The model server gives a request {Window} tokens", props.Window);
        }

        var changed = before is not null && (props.Window != before.Window || props.Slots != before.Slots);
        if (_failing)
            _logger.LogInformation("The model server answers again");

        if (_failing || changed)
        {
            _lastRestart = now;
            Interlocked.Increment(ref _epoch);
        }

        _served[model] = props;
        _lastRead = now;
        _failing = false;
    }

    private async Task<Served?> AskAsync(string model, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(LlamaCppRoute.Of(PropsPath, model), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var root = document.RootElement;
            if (!(root.TryGetProperty("default_generation_settings", out var settings)
                  && settings.TryGetProperty("n_ctx", out var nCtx)
                  && nCtx.TryGetInt32(out var window)
                  && window > 0))
                return null;

            var slots = root.TryGetProperty("total_slots", out var total) && total.TryGetInt32(out var count) && count > 0
                ? count
                : 0;
            var vision = root.TryGetProperty("modalities", out var modalities)
                         && modalities.TryGetProperty("vision", out var reads)
                         && reads.ValueKind == JsonValueKind.True;
            return new Served(window, slots, vision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _asking.Dispose();
    }
}
