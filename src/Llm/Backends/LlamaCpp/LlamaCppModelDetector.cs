using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Inspects the model llama-server serves: <c>GET /props</c> names its file, and <c>POST /apply-template</c> renders a
/// fixed probe conversation through the served chat template, which is matched against each registered family's probe
/// markers. The rendered template is the evidence; the file's name is only what tells one model from the next.
/// </summary>
public sealed class LlamaCppModelDetector : IModelDetector, IDisposable
{
    private const string PropsPath = "/props";
    private const string TemplatePath = "/apply-template";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    // A system message, a person's message and one tool with one argument: every family's template writes its
    // system turn and its tool declarations for this, which is where the markers are.
    private static readonly LlamaCppTemplateRequest Probe = new()
    {
        Messages =
        [
            new LlamaCppMessage { Role = "system", Content = "Probe." },
            new LlamaCppMessage { Role = "user", Content = "Hello." },
        ],
        Tools =
        [
            ToolSchema.BuildFunction(new Models.LlmToolDefinition(
                new Models.Tool("probe_tool"), "Probe.",
                ToolSchema.BuildParameters([new Models.LlmToolParameter("value", "Probe.")]))),
        ],
        ChatTemplateKwargs = new Dictionary<string, bool> { ["enable_thinking"] = false },
    };

    private readonly HttpClient _httpClient;
    private readonly Func<string> _model;
    private readonly ILogger<LlamaCppModelDetector> _logger;

    public LlamaCppModelDetector(IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp, ILogger<LlamaCppModelDetector> logger, ModelProfileSource? model = null)
        : this(options, llamaCpp, logger, handler: null, model)
    {
    }

    internal LlamaCppModelDetector(
        IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp, ILogger<LlamaCppModelDetector> logger, HttpMessageHandler? handler, ModelProfileSource? model = null)
    {
        _logger = logger;
        _model = () => model?.Current.Id ?? options.Value.Model;
        _httpClient = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = options.Value.ConnectTimeout })
        {
            BaseAddress = new Uri(options.Value.Endpoint),
            Timeout = CallTimeout,
        };

        if (!string.IsNullOrWhiteSpace(llamaCpp.Value.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", llamaCpp.Value.ApiKey);
    }

    public async Task<ModelDetection> DetectAsync(CancellationToken cancellationToken)
    {
        try
        {
            var model = _model();
            var props = await _httpClient.GetFromJsonAsync(LlamaCppRoute.Of(PropsPath, model), LlmWireJsonContext.Default.LlamaCppPropsModel, cancellationToken).ConfigureAwait(false);

            using var response = await _httpClient.PostAsJsonAsync(TemplatePath, Probe with { Model = model }, LlmWireJsonContext.Default.LlamaCppTemplateRequest, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync(LlmWireJsonContext.Default.LlamaCppTemplateAnswer, cancellationToken).ConfigureAwait(false);

            return new ModelDetection(props?.ModelPath, ProbeMatch.FamilyOf(answer?.Prompt ?? ""), Probed: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Could not inspect the served model through {Props} and {Template}: {Reason}", PropsPath, TemplatePath, ex.Message);
            return ModelDetection.NotProbed;
        }
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>The part of <c>GET /props</c> the detector reads: the file the server loaded.</summary>
public sealed record LlamaCppPropsModel
{
    [System.Text.Json.Serialization.JsonPropertyName("model_path")] public string? ModelPath { get; init; }
}
