using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Outside.Router;

/// <summary>OpenRouter's own address, with the person's key on every request.</summary>
internal sealed class RouterHttp : IDisposable
{
    public const string Address = "https://openrouter.ai/api/v1/";

    public RouterHttp(IOptions<OutsideOptions> options, HttpMessageHandler? handler = null)
    {
        Client = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }) { BaseAddress = new Uri(Address), Timeout = Timeout.InfiniteTimeSpan };
        if (options.Value.Key.Length > 0)
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Key);
    }

    public HttpClient Client { get; }

    /// <summary>What it answers a question about the account with.</summary>
    /// <exception cref="RouterException">It does not.</exception>
    public async Task<T> ReadAsync<T>(string path, JsonTypeInfo<RouterData<T>> type, CancellationToken cancellationToken) where T : class
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var answer = await Client.GetAsync(path, patience.Token);
            if (answer.StatusCode == HttpStatusCode.Unauthorized)
                throw RouterException.Of(401, null, "");
            answer.EnsureSuccessStatusCode();
            return (await answer.Content.ReadFromJsonAsync(type, patience.Token))?.Data ?? throw new RouterException(RouterTrouble.Other, "OpenRouter answered with nothing.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RouterException(ex is HttpRequestException { StatusCode: not null } or JsonException ? RouterTrouble.Other : RouterTrouble.Unreachable, "OpenRouter cannot be reached. Look at the connection of this computer and ask again.");
        }
    }

    public void Dispose() => Client.Dispose();
}

/// <summary>The models the account may use, and the one that answers.</summary>
internal sealed class RouterCatalogue(RouterHttp http, IOptions<OutsideOptions> options, TimeProvider clock, ILogger<RouterCatalogue> logger) : ILlmContextWindow, ILlmImageInput
{
    // Free, sees the screen, and did the trial's task (kgsm-docs/plans/outside-agents.md). Another one stands in for it the day it is gone.
    private const string Preferred = "particle-ai/particle-1:free";

    // The most of a model's window that is filled: every request is read, and paid for, from its start.
    private const int MostWindow = 200_000;

    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _asking = new(1, 1);
    private volatile Listed? _listed;

    private sealed record Listed(IReadOnlyList<RouterModel> Models, DateTimeOffset At);

    /// <summary>All of them: the free ones first, then the newest, and at the end those that cannot work here.</summary>
    /// <exception cref="RouterException">OpenRouter does not say.</exception>
    public async Task<IReadOnlyList<RouterModel>> AllAsync(CancellationToken cancellationToken)
    {
        await _asking.WaitAsync(cancellationToken);
        try
        {
            if (_listed is { } there && clock.GetUtcNow() - there.At < Fresh)
                return there.Models;
            var models = await http.ReadAsync("models/user", RouterJson.Default.Models, cancellationToken);
            _listed = new Listed([.. models.OrderBy(m => Unfit(m) is not null ? 2 : m.Free ? 0 : 1).ThenByDescending(m => m.Created)], clock.GetUtcNow());
            return _listed.Models;
        }
        finally
        {
            _asking.Release();
        }
    }

    /// <summary>Why a model cannot work here, one of <see cref="OutsideUnfit"/>'s; null when it can.</summary>
    public static string? Unfit(RouterModel model) =>
        model.Id.EndsWith(":batch", StringComparison.Ordinal) ? OutsideUnfit.Later
        : model.Architecture?.OutputModalities?.Contains("text") == false ? OutsideUnfit.Mute
        : model.SupportedParameters?.Contains("tools") != true ? OutsideUnfit.NoTools
        : model.Architecture?.InputModalities?.Contains("image") != true ? OutsideUnfit.Blind : null;

    /// <summary>The one that answers: what the person chose while there is such a one, and else a free one.</summary>
    /// <exception cref="RouterException">OpenRouter does not say which there are.</exception>
    public async Task<RouterModel> ChosenAsync(CancellationToken cancellationToken)
    {
        var all = await AllAsync(cancellationToken);
        var wanted = options.Value.Options.GetValueOrDefault("model");
        if (all.FirstOrDefault(m => m.Id == wanted && Unfit(m) is null) is { } chosen)
            return chosen;
        if (!string.IsNullOrEmpty(wanted))
            logger.LogWarning("OpenRouter has no {Model} for this account that can work here, and another one answers", wanted);
        return all.FirstOrDefault(m => m.Id == Preferred) ?? all.FirstOrDefault(m => Unfit(m) is null) ?? throw new RouterException(RouterTrouble.Other, "OpenRouter has no model for this account that sees the screen.");
    }

    /// <summary>How hard it reasons; null for one that has no such choice.</summary>
    public string? EffortOf(RouterModel model) => model.Reasoning?.SupportedEfforts is not { Count: > 0 } efforts ? null
        : options.Value.Options.GetValueOrDefault("effort") is { } wanted && efforts.Contains(wanted) ? wanted : model.Reasoning.DefaultEffort ?? efforts[0];

    /// <summary>The same where the person chose it, and else nothing: its maker's own holds.</summary>
    public string? SetEffortOf(RouterModel model) => options.Value.Options.ContainsKey("effort") ? EffortOf(model) : null;

    /// <summary>A model as people call it: OpenRouter puts its maker before the name, and says of a free one that it is.</summary>
    public static string NameOf(RouterModel model) => (model.Name ?? model.Id).Replace(" (free)", "", StringComparison.Ordinal);

    int ILlmContextWindow.Current => WindowOf(_listed?.Models.FirstOrDefault(m => m.Id == options.Value.Options.GetValueOrDefault("model")));

    async Task<int> ILlmContextWindow.GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            return WindowOf(await ChosenAsync(cancellationToken));
        }
        catch (RouterException)
        {
            // The request itself will say so.
            return WindowOf(null);
        }
    }

    private static int WindowOf(RouterModel? model) => Math.Min(model?.ContextLength ?? 128_000, MostWindow);

    // Only models that see are asked. How many tokens a picture takes differs, and is guessed high.
    private static readonly ImageInput Reads = new(true, 2700);

    ImageInput ILlmImageInput.Current => Reads;

    Task<ImageInput> ILlmImageInput.GetAsync(CancellationToken cancellationToken) => Task.FromResult(Reads);
}
