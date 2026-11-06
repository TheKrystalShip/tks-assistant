using Microsoft.Extensions.Logging;

using TheKrystalShip.Vision;

namespace TheKrystalShip.Harness.Images;

/// <summary>
/// The image daemon as the harness uses it. A host without one answers with an absence, never an exception:
/// that is the ordinary case.
/// </summary>
internal interface IImageBackend
{
    /// <summary>The presets a job may name, or null when no daemon answers.</summary>
    Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Draws <paramref name="job"/>, reporting its place and progress as it goes. Throws <see cref="VisionException"/>
    /// when no picture comes of it; cancelling the token withdraws the job.
    /// </summary>
    Task<GeneratedImage> GenerateAsync(ImageJob job, IProgress<VisionProgress> progress, CancellationToken cancellationToken);
}

/// <summary>The backend of a harness with image drawing turned off.</summary>
internal sealed class NoImageBackend : IImageBackend
{
    public Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PresetInfo>?>(null);

    public Task<GeneratedImage> GenerateAsync(ImageJob job, IProgress<VisionProgress> progress, CancellationToken cancellationToken) =>
        throw new VisionException(FailureReasons.Unavailable, "This host draws no pictures.");
}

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
