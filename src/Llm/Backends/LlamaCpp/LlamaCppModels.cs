using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends.Scheduling;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Has llama-server, as a router, put one model in another's place (<c>POST /models/load</c>). With room for one
/// (<c>--models-max 1</c>) it ends the other's process first.
/// </summary>
public sealed class LlamaCppModels : IModelLoader, IDisposable
{
    private const string ModelsPath = "/models";
    private const string LoadPath = "/models/load";
    private static readonly TimeSpan LookAgain = TimeSpan.FromMilliseconds(200);

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _time;

    public LlamaCppModels(IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp)
        : this(options, llamaCpp, new HttpClientHandler(), TimeProvider.System)
    {
    }

    internal LlamaCppModels(IOptions<LlmBackendOptions> options, IOptions<LlamaCppOptions> llamaCpp, HttpMessageHandler handler, TimeProvider time)
    {
        _time = time;
        _httpClient = new HttpClient(handler) { BaseAddress = new Uri(options.Value.Endpoint), Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrWhiteSpace(llamaCpp.Value.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", llamaCpp.Value.ApiKey);
    }

    /// <inheritdoc/>
    public async Task<bool> LoadAsync(string model, CancellationToken cancellationToken)
    {
        if (await StatusAsync(model, cancellationToken).ConfigureAwait(false) is not { } before)
            return false;

        if (before.Value is not (Loaded or Loading))
        {
            using var asked = await _httpClient.PostAsJsonAsync(
                LoadPath, new LlamaCppLoadRequest(model), LlmWireJsonContext.Default.LlamaCppLoadRequest, cancellationToken).ConfigureAwait(false);
            // Another client may have asked for it in between, which the server refuses: what it says of the model decides.
        }

        while (await StatusAsync(model, cancellationToken).ConfigureAwait(false) is { } now)
        {
            if (now.Value == Loaded)
                return true;
            if (now.Value != Loading)
                return false;
            await Task.Delay(LookAgain, _time, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private const string Loaded = "loaded";
    private const string Loading = "loading";

    // Null when the server has no such model.
    private async Task<LlamaCppModelStatus?> StatusAsync(string model, CancellationToken cancellationToken)
    {
        var list = await _httpClient.GetFromJsonAsync(ModelsPath, LlmWireJsonContext.Default.LlamaCppModelList, cancellationToken).ConfigureAwait(false);
        return list?.Data.FirstOrDefault(m => m.Id == model || m.Aliases?.Contains(model) == true)?.Status;
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>The body of <c>POST /models/load</c>.</summary>
public sealed record LlamaCppLoadRequest([property: JsonPropertyName("model")] string Model);

/// <summary>The part of <c>GET /models</c> that is read.</summary>
public sealed record LlamaCppModelList([property: JsonPropertyName("data")] IReadOnlyList<LlamaCppModelEntry> Data);

/// <summary>A model of the router's.</summary>
public sealed record LlamaCppModelEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases")] IReadOnlyList<string>? Aliases,
    [property: JsonPropertyName("status")] LlamaCppModelStatus? Status);

/// <summary>Whether a model is loaded, in the server's word for it.</summary>
public sealed record LlamaCppModelStatus([property: JsonPropertyName("value")] string Value);
