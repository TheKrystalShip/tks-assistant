using TheKrystalShip.Harness.Images;
using TheKrystalShip.Vision;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// An image daemon the test drives: no socket and no card. What it was asked is kept; what it draws is a
/// few bytes, and a test holds a draw open to keep a job running.
/// </summary>
internal sealed class FakeImageBackend : IImageBackend
{
    /// <summary>The bytes of the picture it draws.</summary>
    public static readonly byte[] Picture = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private readonly List<ImageJob> _jobs = [];

    /// <summary>The one preset of the reference host.</summary>
    public static PresetInfo Food { get; } = new(
        "food", "Food photography", new PictureSize(512, 512), new PictureSize(768, 512), new PictureSize(512, 768),
        MaxPixels: 393_216, DefaultSteps: 25, DefaultCfg: 7);

    /// <summary>The presets it lists; null is a daemon that does not answer.</summary>
    public IReadOnlyList<PresetInfo>? Presets { get; set; } = [Food];

    /// <summary>Awaited inside every draw once the job has its turn, so a test can hold the job there.</summary>
    public Func<ImageJob, CancellationToken, Task>? Hold { get; set; }

    /// <summary>Set to fail every draw.</summary>
    public VisionException? Failure { get; set; }

    public IReadOnlyList<ImageJob> Jobs
    {
        get { lock (_jobs) return [.. _jobs]; }
    }

    public Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken) => Task.FromResult(Presets);

    public async Task<GeneratedImage> GenerateAsync(ImageJob job, IProgress<VisionProgress> progress, CancellationToken cancellationToken)
    {
        lock (_jobs)
            _jobs.Add(job);

        progress.Report(new VisionProgress(ProgressStage.Queued, Place: 1));
        progress.Report(new VisionProgress(ProgressStage.Preparing));
        if (Hold is { } hold)
            await hold(job, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is { } failure)
            throw failure;

        progress.Report(new VisionProgress(ProgressStage.Sampling, Step: 1, Of: job.Steps ?? 25));
        progress.Report(new VisionProgress(ProgressStage.Sampling, Step: job.Steps ?? 25, Of: job.Steps ?? 25));
        return new GeneratedImage(
            new ResolvedJob(job.Preset, job.Prompt, job.Width!.Value, job.Height!.Value, job.Seed!.Value, job.Steps!.Value, job.Cfg!.Value),
            Picture);
    }
}

/// <summary>A clock a test moves.</summary>
internal sealed class SettableClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public void Advance(TimeSpan by) => _now += by;
}
