using Microsoft.Extensions.Logging;

using TheKrystalShip.Gpu;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// The embedding model as a tenant of the card's broker (tks-gpu): each embedding is a job that holds a ticket while it
/// runs, the model stays loaded between jobs, and when the broker asks for the memory back (speech or image generation
/// needs it) the model is unloaded. The next embedding queues behind them and loads it again.
/// </summary>
/// <remarks>
/// An embedding stands beside a person's message, so it waits for the card <see cref="EmbeddingGpuOptions.WaitSeconds"/> at
/// most: a message that comes while the card is busy is searched by its words alone, and the entries waiting for a
/// vector are taken up by the next pass of the sweep.
/// </remarks>
internal sealed class GpuLeasedEmbedder : ITextEmbedder, IAsyncDisposable
{
    private readonly ITextEmbedder _inner;
    private readonly Func<CancellationToken, Task<bool>> _unload;
    private readonly IGpuClient _gpu;
    private readonly EmbeddingGpuOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    public GpuLeasedEmbedder(
        ITextEmbedder inner, Func<CancellationToken, Task<bool>> unload, IGpuClient gpu, EmbeddingGpuOptions options, ILogger logger,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _inner = inner;
        _unload = unload;
        _gpu = gpu;
        _options = options;
        _logger = logger;
        _gpu.Releasing = ReleaseAsync;
    }

    public string? Model => _inner.Model;

    public bool EmbedsPictures => _inner.EmbedsPictures;

    public Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken) =>
        LeasedAsync($"{input.Kind}'s", () => _inner.EmbedAsync(input, cancellationToken), cancellationToken);

    public Task<TextEmbedding?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        LeasedAsync("picture's", () => _inner.EmbedPictureAsync(mimeType, bytes, cancellationToken), cancellationToken);

    private async Task<TextEmbedding?> LeasedAsync(string what, Func<Task<TextEmbedding?>> embed, CancellationToken cancellationToken)
    {
        GpuLease lease;
        using (var waited = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _options.WaitSeconds)), _clock))
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, waited.Token))
        {
            try
            {
                lease = await _gpu.AcquireAsync($"embed-{Guid.NewGuid():N}", _options.BudgetMiB, cancellationToken: waiting.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("The card stayed busy for a {Kind} embedding; it goes without", what);
                return null;
            }
            catch (GpuRejectedException ex)
            {
                _logger.LogWarning("The card's broker refused the embedding model: {Reason}", ex.Reason);
                return null;
            }
        }

        await using (lease)
            return await embed();
    }

    // The broker asks for the memory back once no embedding runs: the model is unloaded before the broker is answered.
    private async Task ReleaseAsync(string reason, CancellationToken cancellationToken)
    {
        if (!await _unload(cancellationToken))
            _logger.LogWarning("The embedding model was asked to give the card back ({Reason}) and did not unload", reason);
    }

    public async ValueTask DisposeAsync()
    {
        // Nothing of the harness's stays on the card once it stops.
        await _unload(CancellationToken.None);
        await _gpu.ReleaseAsync();
        await _gpu.DisposeAsync();
    }
}

/// <summary>
/// The embedding model's tenancy of the card's broker, bound from <c>Llm:Embedding:Gpu</c>. With no
/// <see cref="BudgetMiB"/> the embedding model is used without asking the broker.
/// </summary>
public sealed class EmbeddingGpuOptions
{
    public const string Section = "Llm:Embedding:Gpu";

    /// <summary>The broker's socket.</summary>
    public string SocketPath { get; set; } = "/run/tks-gpu/gpu.sock";

    /// <summary>The tenant the broker knows the embedding model as.</summary>
    public string Tenant { get; set; } = "embedding";

    /// <summary>The video memory the loaded model takes at its peak, measured on the card; 0 for no broker.</summary>
    public int BudgetMiB { get; set; }

    /// <summary>How long an embedding waits for the card before the message goes without it.</summary>
    public int WaitSeconds { get; set; } = 5;
}
