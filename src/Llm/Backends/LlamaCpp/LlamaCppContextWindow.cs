using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// The window llama-server gives one request, as the server itself reports it.
/// </summary>
/// <remarks>
/// <para>
/// llama-server fixes its context at launch and divides it evenly between its slots, so a request has
/// <c>-c / -np</c> tokens — and a server shared by several assistants may sit on another machine, where
/// a number configured beside each assistant drifts the moment the server's slots change. The server
/// states the per-slot figure in <c>GET /props</c> as <c>default_generation_settings.n_ctx</c>, so that
/// is what is used.
/// </para>
/// <para>
/// Asked at most once a minute: a restart with another slot count is noticed within that, and a turn
/// costs no extra round trip in between. Where the server cannot be asked, the last answer it gave
/// stands, and before it has given one <c>Llm:ContextWindow</c> does.
/// </para>
/// </remarks>
public sealed class LlamaCppContextWindow : ILlmContextWindow, IDisposable
{
    private const string PropsPath = "/props";

    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _httpClient;
    private readonly int _configured;
    private readonly TimeProvider _time;
    private readonly ILogger<LlamaCppContextWindow> _logger;

    private int? _reported;
    private DateTimeOffset _askAgainAt = DateTimeOffset.MinValue;
    private bool _failing;

    public LlamaCppContextWindow(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppContextWindow> logger)
        : this(options, llamaCppOptions, logger, new HttpClientHandler(), TimeProvider.System)
    {
    }

    internal LlamaCppContextWindow(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppContextWindow> logger,
        HttpMessageHandler handler,
        TimeProvider time)
    {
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

    public int Current => _reported ?? _configured;

    public async Task<int> GetAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        if (now < _askAgainAt)
            return Current;

        var reported = await AskAsync(cancellationToken).ConfigureAwait(false);
        if (reported is { } window)
        {
            if (window != _reported)
            {
                if (window != _configured)
                    _logger.LogInformation(
                        "The model server gives a request {Window} tokens; Llm:ContextWindow says {Configured}, and the server's figure is used",
                        window, _configured);
                else
                    _logger.LogInformation("The model server gives a request {Window} tokens", window);
            }
            if (_failing)
                _logger.LogInformation("The model server reports its context window again");

            _reported = window;
            _failing = false;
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

        return Current;
    }

    private async Task<int?> AskAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(PropsPath, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return document.RootElement.TryGetProperty("default_generation_settings", out var settings)
                   && settings.TryGetProperty("n_ctx", out var nCtx)
                   && nCtx.TryGetInt32(out var window)
                   && window > 0
                ? window
                : null;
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

    public void Dispose() => _httpClient.Dispose();
}
