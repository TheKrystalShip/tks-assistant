using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Whether llama-server is answering anyone now (<c>GET /slots</c>), whichever client asked. A server shared by several
/// programs is busy with requests the scheduler here knows nothing of.
/// </summary>
public sealed class LlamaCppSlots : IDisposable
{
    private const string SlotsPath = "/slots";
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _httpClient;
    private readonly Func<string> _slots;

    public LlamaCppSlots(IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp, ModelProfileSource? model = null)
        : this(options, llamaCpp, new HttpClientHandler(), model)
    {
    }

    internal LlamaCppSlots(IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp, HttpMessageHandler handler, ModelProfileSource? model = null)
    {
        _slots = () => LlamaCppRoute.Of(SlotsPath, model?.Current.Id ?? options.Value.Model);
        _httpClient = new HttpClient(handler) { BaseAddress = new Uri(options.Value.Endpoint), Timeout = AskTimeout };
        if (!string.IsNullOrWhiteSpace(llamaCpp.Value.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", llamaCpp.Value.ApiKey);
    }

    /// <summary>Whether any slot runs a request; null when the server does not say.</summary>
    public async Task<bool?> BusyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync(_slots(), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var slots = await JsonSerializer.DeserializeAsync(stream, LlmWireJsonContext.Default.ListLlamaCppSlot, cancellationToken)
                .ConfigureAwait(false);
            return slots?.Any(s => s.Processing);
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>The part of a slot of <c>GET /slots</c> that says whether it works.</summary>
public sealed record LlamaCppSlot
{
    [JsonPropertyName("is_processing")] public bool Processing { get; init; }
}
