using Microsoft.Extensions.Logging;

using TheKrystalShip.Vision;

namespace TheKrystalShip.Harness.Images;

/// <summary>
/// The daemon behind its unix socket. Connecting is what starts a socket-activated daemon, so this never
/// launches a process or knows whether the image program is up.
/// </summary>
internal sealed class DaemonImageBackend(string socketPath, ILoggerFactory loggers) : IImageBackend
{
    private readonly VisionClient _client = new(
        new VisionClientOptions { SocketPath = socketPath }, loggers.CreateLogger<VisionClient>());

    public Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken) =>
        _client.PresetsAsync(cancellationToken);

    public Task<GeneratedImage> GenerateAsync(ImageJob job, IProgress<VisionProgress> progress, CancellationToken cancellationToken) =>
        _client.GenerateAsync(job, progress, cancellationToken);
}
