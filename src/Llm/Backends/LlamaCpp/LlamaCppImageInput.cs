using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Whether llama-server's model reads images, and what one costs it, measured.
/// </summary>
/// <remarks>
/// <para>
/// Whether it reads them is <c>modalities.vision</c> in <c>GET /props</c>, which
/// <see cref="LlamaCppContextWindow"/> reads. What one costs the server does not state: it resizes every
/// image to a token budget fixed at launch (<c>--image-min-tokens</c>, <c>--image-max-tokens</c>). So it
/// is measured: the same one-word request once alone and once with a large blank image, each answering one
/// token, and the difference in the prompt tokens the server counted is the most an image costs. A picture scaled to
/// fill the budget (<see cref="PictureScale"/>) comes to that or a few tiles less.
/// </para>
/// <para>
/// Measured once each time the server is seen to restart (<see cref="IBackendTopology.Epoch"/>), when the
/// image is first asked about. The two requests take a slot like any other and push its cached prefix out, so
/// the scheduler asks before it warms a prompt, while every cache is cold anyway.
/// A measurement that fails leaves images refused until one succeeds, and is tried again on the next ask.
/// </para>
/// </remarks>
public sealed class LlamaCppImageInput : ILlmImageInput, IDisposable
{
    private const string CompletionsPath = "/v1/chat/completions";

    // A blank picture larger than any budget: the server scales it down to the most tokens a picture takes there. Its
    // shape is 10 to 7, which fills the budgets of 70, 280 and 1,120 square tiles to the last one.
    private static readonly string LargePng = Convert.ToBase64String(PictureScale.Png(new byte[2400 * 1680 * 3], 2400, 1680));

    private readonly LlamaCppContextWindow _window;
    private readonly HttpClient _httpClient;
    private readonly Func<string> _model;
    private readonly ILogger<LlamaCppImageInput> _logger;
    private readonly SemaphoreSlim _measuring = new(1, 1);

    private ImageInput _current = ImageInput.None;
    // The restart, and the model, the answer was measured after.
    private volatile Measurement? _measured;

    private sealed record Measurement(long Epoch, string Model);

    public LlamaCppImageInput(
        LlamaCppContextWindow window,
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppImageInput> logger,
        ModelProfileSource? model = null)
        : this(window, options, llamaCppOptions, logger, new HttpClientHandler(), model)
    {
    }

    internal LlamaCppImageInput(
        LlamaCppContextWindow window,
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppImageInput> logger,
        HttpMessageHandler handler,
        ModelProfileSource? model = null)
    {
        _window = window;
        _logger = logger;
        // A measurement queues behind whatever the server is generating, so it waits as a turn would.
        _model = () => model?.Current.Id ?? options.Value.Model;
        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.Value.Endpoint),
            Timeout = TimeSpan.FromMinutes(2),
        };
        if (!string.IsNullOrWhiteSpace(llamaCppOptions.Value.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", llamaCppOptions.Value.ApiKey);
    }

    public ImageInput Current => _current;

    public async Task<ImageInput> GetAsync(CancellationToken cancellationToken = default)
    {
        await _window.RefreshAsync(force: false, cancellationToken).ConfigureAwait(false);
        if (!_window.Vision)
            return _current = ImageInput.None;

        var asked = new Measurement(_window.Epoch, _model());
        if (IsMeasured(asked))
            return _current;
        using var here = _window.TryEnter();
        if (here is null)
            return _current;

        await _measuring.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsMeasured(asked))
                return _current;

            var alone = await PromptTokensAsync(withImage: false, cancellationToken).ConfigureAwait(false);
            var withImage = alone is null ? null : await PromptTokensAsync(withImage: true, cancellationToken).ConfigureAwait(false);
            if (alone is { } a && withImage is { } b && b > a)
            {
                _current = new ImageInput(true, b - a);
                _measured = asked;
                _logger.LogInformation("The model reads images; one costs {Tokens} tokens of the window", b - a);
            }
            else
            {
                _current = ImageInput.None;
                _logger.LogWarning("Could not measure what an image costs the model server; images are refused until it can be");
            }

            return _current;
        }
        finally
        {
            _measuring.Release();
        }
    }

    private bool IsMeasured(Measurement asked) => asked == _measured && _current.Accepted;

    private async Task<int?> PromptTokensAsync(bool withImage, CancellationToken cancellationToken)
    {
        var body = new StringBuilder($"{{\"model\":\"{JsonEncodedText.Encode(_model())}\",");
        body.Append("\"messages\":[{\"role\":\"user\",\"content\":");
        body.Append(withImage
            ? "[{\"type\":\"text\",\"text\":\"Hi\"},{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:image/png;base64," + LargePng + "\"}}]"
            : "\"Hi\"");
        body.Append("}],\"max_tokens\":1,\"cache_prompt\":false,\"chat_template_kwargs\":{\"enable_thinking\":false}}");

        try
        {
            using var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(CompletionsPath, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return document.RootElement.TryGetProperty("usage", out var usage)
                   && usage.TryGetProperty("prompt_tokens", out var tokens)
                   && tokens.TryGetInt32(out var count)
                ? count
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

    public void Dispose()
    {
        _httpClient.Dispose();
        _measuring.Dispose();
    }
}
