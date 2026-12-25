using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Vision;

namespace TheKrystalShip.Harness.Images;

/// <summary>Whose picture a job draws, and for which conversation.</summary>
/// <param name="Plugin">The plugin the person is using.</param>
/// <param name="Subject">The person.</param>
/// <param name="ConversationId">The plugin's id for the conversation.</param>
/// <param name="DisplayName">What the person is called, for the record of a job they submitted.</param>
internal sealed record ImageContext(string Plugin, string Subject, string ConversationId, string DisplayName)
{
    /// <summary>The person's scope in the stores.</summary>
    public string Owner => ConversationKeys.ScopeOf(Subject);

    /// <summary>The conversation's key in the stores.</summary>
    public string ConversationKey => ConversationKeys.Of(Subject, ConversationId);
}

/// <summary>A job that was not run, and why.</summary>
/// <param name="Reason">An <see cref="ImageFailures"/> token.</param>
/// <param name="Message">What is wrong, in words for the person and the model.</param>
internal sealed record ImageRefusal(string Reason, string Message);

/// <summary>What a job came to: a picture, or the refusal that explains why not.</summary>
internal sealed record ImageResult(ConversationImage? Image, ImageRefusal? Refusal)
{
    public static ImageResult Drew(ConversationImage image) => new(image, null);

    public static ImageResult Failed(string reason, string message) => new(null, new ImageRefusal(reason, message));
}

/// <summary>
/// Draws pictures for people: validates a job against the daemon's presets, holds the person to their share
/// of the queue, runs it, keeps the picture undecided with the conversation and tells every surface how it
/// went. A job is the model's call (its frames go to the turn) or the person's form (its frames go to the
/// person's event stream, and the finished picture is recorded in the conversation as a call of the tool).
/// </summary>
internal sealed class ImageService(
    IImageBackend backend,
    IImageStore store,
    IConversationStore conversations,
    PersonEvents events,
    IOptions<ImageOptions> options,
    TimeProvider clock,
    ILogger<ImageService> logger,
    ICardShare card) : IDisposable
{
    private const string Png = "image/png";

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Subject), int> _inFlight = [];
    private readonly Dictionary<string, Running> _running = [];
    private readonly CancellationTokenSource _stopping = new();
    private IReadOnlyList<PresetInfo>? _presets;
    private DateTimeOffset _presetsAt;

    private sealed record Running(string Plugin, string Subject, string ConversationId, CancellationTokenSource Cancel);

    /// <summary>Whether the harness is set to draw pictures at all.</summary>
    public bool Enabled => options.Value.Enabled && !string.IsNullOrWhiteSpace(options.Value.SocketPath);

    /// <summary>How long an undecided picture lasts.</summary>
    public TimeSpan UndecidedRetention => options.Value.UndecidedRetention;

    // ---- presets ------------------------------------------------------------------------------

    /// <summary>The presets a job may name; null when the daemon does not answer.</summary>
    public async Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
            return null;

        lock (_gate)
        {
            if (_presets is not null && clock.GetUtcNow() - _presetsAt < options.Value.PresetsCache)
                return _presets;
        }

        var listed = await backend.PresetsAsync(cancellationToken);
        lock (_gate)
        {
            if (listed is { Count: > 0 })
            {
                _presets = listed;
                _presetsAt = clock.GetUtcNow();
            }
            else
            {
                _presets = null;
            }
        }

        return listed is { Count: > 0 } ? listed : null;
    }

    /// <summary>
    /// The presets and bounds a form is built from. It draws nothing when the daemon does not answer, or when the card's broker
    /// says a job cannot fit beside the models that hold the card always.
    /// </summary>
    public async Task<ImagePresets> DescribeAsync(CancellationToken cancellationToken)
    {
        var presets = await PresetsAsync(cancellationToken);
        var fits = await FitsAsync(cancellationToken);
        return new ImagePresets
        {
            Available = presets is not null && fits,
            Presets = presets?.Select(PresetOf).ToList() ?? [],
            UndecidedDays = (int)options.Value.UndecidedRetention.TotalDays,
            Limits = new ImageLimits
            {
                MaxPromptLength = ImageJobRules.MaxPromptLength,
                MinSteps = ImageJobRules.MinSteps,
                MaxSteps = ImageJobRules.MaxSteps,
                MinCfg = ImageJobRules.MinCfg,
                MaxCfg = ImageJobRules.MaxCfg,
                MinSide = ImageJobRules.MinSide,
                MaxSide = ImageJobRules.MaxSide,
                SideMultiple = ImageJobRules.SideMultiple,
                MaxSeed = ImageJobRules.MaxSeed,
                MaxJobs = options.Value.MaxJobsPerPerson,
            },
        };
    }

    // Whether a job has room beside the models that hold the card while the assistant is used; true when the card is not known.
    private async Task<bool> FitsAsync(CancellationToken cancellationToken) =>
        (await card.ReadAsync(cancellationToken))?.Fits(options.Value.BrokerTenant) != false;

    private static ImagePreset PresetOf(PresetInfo preset) => new()
    {
        Id = preset.Id,
        Label = preset.Label,
        Square = SizeOf(preset.Square),
        Landscape = SizeOf(preset.Landscape),
        Portrait = SizeOf(preset.Portrait),
        MaxPixels = preset.MaxPixels,
        DefaultSteps = preset.DefaultSteps,
        DefaultCfg = preset.DefaultCfg,
    };

    private static ImageSize SizeOf(PictureSize size) => new() { Width = size.Width, Height = size.Height };

    // ---- jobs ---------------------------------------------------------------------------------

    /// <summary>
    /// Checks <paramref name="body"/> against its preset and returns the job with every choice made, or what is
    /// wrong with it. Nothing is drawn.
    /// </summary>
    public async Task<(ResolvedJob? Job, ImageRefusal? Refusal)> PrepareAsync(ImageJobBody body, CancellationToken cancellationToken)
    {
        var presets = await PresetsAsync(cancellationToken);
        // A job that has no room beside the language model is refused here: the broker would let it wait until the assistant
        // is no longer used, and the turn that asked for it is a use.
        if (presets is null || !await FitsAsync(cancellationToken))
            return (null, new ImageRefusal(ImageFailures.Unavailable, "This host cannot draw pictures right now."));

        var wanted = string.IsNullOrWhiteSpace(body.Preset) ? presets[0].Id : body.Preset.Trim();
        var preset = presets.FirstOrDefault(p => string.Equals(p.Id, wanted, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return (null, new ImageRefusal(
                ImageFailures.UnknownPreset,
                $"There is no preset \"{wanted}\". The presets are: {string.Join(", ", presets.Select(p => p.Id))}."));

        Aspect? aspect = null;
        if (!string.IsNullOrWhiteSpace(body.Aspect))
        {
            aspect = body.Aspect.Trim().ToLowerInvariant() switch
            {
                ImageAspects.Square => Aspect.Square,
                ImageAspects.Landscape => Aspect.Landscape,
                ImageAspects.Portrait => Aspect.Portrait,
                _ => null,
            };
            if (aspect is null)
                return (null, new ImageRefusal(
                    ImageFailures.InvalidJob,
                    $"aspect is {ImageAspects.Square}, {ImageAspects.Landscape} or {ImageAspects.Portrait}; \"{body.Aspect}\" is none of them."));
        }

        var job = new ImageJob(preset.Id, body.Prompt ?? "", aspect, body.Width, body.Height, body.Seed, body.Steps, body.Cfg);
        var resolved = ImageJobRules.Resolve(job, preset, () => Random.Shared.NextInt64(ImageJobRules.MaxSeed + 1), out var problems);
        return resolved is null
            ? (null, new ImageRefusal(
                ImageFailures.InvalidJob, string.Join("; ", problems.Select(p => $"{Camel(p.Field)}: {p.Message}"))))
            : (resolved, null);
    }

    /// <summary>
    /// Runs the model's job: prepared, drawn and kept, its frames handed to <paramref name="report"/> (the turn's
    /// stream). Cancelling <paramref name="cancellationToken"/> withdraws it.
    /// </summary>
    public async Task<ImageResult> DrawAsync(
        ImageContext context, ImageJobBody body, Action<HarnessFrame> report, CancellationToken cancellationToken)
    {
        var imageId = NewId();
        var (job, refusal) = await PrepareAsync(body, cancellationToken);
        if (job is null)
            return Refuse(context, imageId, refusal!, report);

        if (!TryEnter(context))
            return Refuse(context, imageId, Busy, report);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        Register(imageId, context, cancel);
        try
        {
            return await RunAsync(context, job, imageId, report, cancel.Token);
        }
        finally
        {
            Leave(imageId, context);
        }
    }

    /// <summary>
    /// Starts the person's job in the background and answers with the id its picture will have. The picture, or
    /// the failure, arrives as a frame on the person's event stream; a picture drawn is also recorded in the
    /// conversation as a call of <c>generate_image</c>.
    /// </summary>
    public async Task<(string? ImageId, ImageRefusal? Refusal)> SubmitAsync(
        ImageContext context, ImageJobBody body, CancellationToken cancellationToken)
    {
        var (job, refusal) = await PrepareAsync(body, cancellationToken);
        if (job is null)
            return (null, refusal);

        if (!TryEnter(context))
            return (null, Busy);

        var imageId = NewId();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        Register(imageId, context, cancel);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await RunAsync(
                    context, job, imageId, frame => events.Publish(context.Plugin, context.Subject, frame), cancel.Token);
                if (result.Image is { } image)
                    await RecordAsync(context, job, image, cancel.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Image job {Image} of {Plugin} failed unexpectedly", imageId, context.Plugin);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Leave(imageId, context);
                cancel.Dispose();
            }
        }, CancellationToken.None);
        return (imageId, null);
    }

    /// <summary>Withdraws a job of the person's that has not drawn its picture; false when they have none with this id.</summary>
    public bool Cancel(string plugin, string subject, string imageId)
    {
        Running? running;
        lock (_gate)
            running = _running.GetValueOrDefault(imageId);

        if (running is null || running.Plugin != plugin || running.Subject != subject)
            return false;

        try
        {
            running.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        return true;
    }

    private async Task<ImageResult> RunAsync(
        ImageContext context, ResolvedJob job, string imageId, Action<HarnessFrame> report, CancellationToken cancellationToken)
    {
        var run = new ImageJob(job.Preset, job.Prompt, null, job.Width, job.Height, job.Seed, job.Steps, job.Cfg);
        var progress = new InlineProgress(step => report(FrameOf(context, imageId, step)));
        try
        {
            var drawn = await backend.GenerateAsync(run, progress, cancellationToken);
            var now = clock.GetUtcNow();
            var info = InfoOf(drawn.Job);
            await store.SaveAsync(
                context.Plugin, context.Owner, context.ConversationKey, imageId,
                JsonSerializer.Serialize(info, AgentContractsJsonContext.Default.ImageJobInfo), Png, drawn.Png, now, CancellationToken.None);

            var image = new ConversationImage
            {
                Id = imageId,
                ConversationId = context.ConversationId,
                State = ImageStates.Undecided,
                CreatedAt = now,
                ExpiresAt = now + options.Value.UndecidedRetention,
                Job = info,
                MimeType = Png,
                Size = drawn.Png.Length,
            };
            report(new ImageReadyFrame { ImageId = imageId, ConversationId = context.ConversationId, Image = image });
            return ImageResult.Drew(image);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Refuse(context, imageId, new ImageRefusal(ImageFailures.Cancelled, "The picture was withdrawn."), report);
        }
        catch (VisionException ex)
        {
            logger.LogInformation("Image job {Image} of {Plugin} failed: {Reason}: {Message}", imageId, context.Plugin, ex.Reason, ex.Message);
            return Refuse(context, imageId, Explain(ex), report);
        }
    }

    // What the person and the model read of a failure. The daemon's own message is for the log.
    private static ImageRefusal Explain(VisionException ex) => ex.Reason switch
    {
        FailureReasons.InvalidJob => new(ImageFailures.InvalidJob, string.Join("; ", ex.Problems.Select(p => $"{Camel(p.Field)}: {p.Message}"))),
        FailureReasons.UnknownPreset => new(ImageFailures.UnknownPreset, "The preset is not one this host has."),
        FailureReasons.Busy => Busy,
        FailureReasons.Unavailable => new(ImageFailures.Unavailable, "This host cannot draw pictures right now."),
        FailureReasons.Cancelled => new(ImageFailures.Cancelled, "The picture was withdrawn."),
        _ => new(ImageFailures.Failed, "The image program failed, so nothing was drawn."),
    };

    private static readonly ImageRefusal Busy = new(
        ImageFailures.Busy, "Too many pictures are waiting for the card. Try again in a moment.");

    private static ImageResult Refuse(ImageContext context, string imageId, ImageRefusal refusal, Action<HarnessFrame> report)
    {
        report(new ImageFailedFrame
        {
            ImageId = imageId,
            ConversationId = context.ConversationId,
            Reason = refusal.Reason,
            Message = refusal.Message,
        });
        return new ImageResult(null, refusal);
    }

    private static HarnessFrame FrameOf(ImageContext context, string imageId, VisionProgress step) => step.Stage switch
    {
        ProgressStage.Queued => new ImageQueuedFrame { ImageId = imageId, ConversationId = context.ConversationId, Place = step.Place },
        ProgressStage.Preparing => new ImageProgressFrame { ImageId = imageId, ConversationId = context.ConversationId },
        _ => new ImageProgressFrame { ImageId = imageId, ConversationId = context.ConversationId, Step = step.Step, Of = step.Of },
    };

    // The finished picture of a submitted job, as the call it is: a turn with the job as the arguments and
    // the account of the picture as the result, so a replay shows the model what was drawn and a surface
    // shows the card in its place.
    private async Task RecordAsync(ImageContext context, ResolvedJob job, ConversationImage image, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var arguments = JsonSerializer.SerializeToElement(
            new ImageJobBody
            {
                Preset = job.Preset, Prompt = job.Prompt, Width = job.Width, Height = job.Height,
                Seed = job.Seed, Steps = job.Steps, Cfg = job.Cfg,
            },
            AgentContractsJsonContext.Default.ImageJobBody);
        var call = new RecordedToolCall(
            new Tool(BaseTools.GenerateImage),
            arguments,
            ImageTools.Account(image),
            DurationMs: 0,
            Card: JsonSerializer.SerializeToElement(image, AgentContractsJsonContext.Default.ConversationImage),
            Title: BaseTools.GenerateImageTitle,
            Kind: ToolClasses.Write,
            Outcome: "image");

        await conversations.AppendTurnAsync(
            context.Plugin,
            new ConversationTurnRecord
            {
                ConversationId = context.ConversationKey,
                UserDisplay = string.IsNullOrWhiteSpace(context.DisplayName) ? null : context.DisplayName,
                StartedAt = now,
                CompletedAt = now,
                UserPrompt = job.Prompt,
                SystemPromptHash = "image-form",
                Tools = [call],
                Iterations = 0,
                Outcome = TurnOutcome.Ok,
                Think = false,
            },
            cancellationToken);
        events.Publish(
            context.Plugin, context.Subject,
            new ConversationUpdatedEvent { ConversationId = context.ConversationId, Change = ConversationChanges.Turn });
    }

    // ---- the person's choice ------------------------------------------------------------------

    /// <summary>Keeps a picture with its conversation; false when the person has none with this id.</summary>
    public async Task<bool> KeepAsync(string plugin, string subject, string conversationId, string imageId, CancellationToken cancellationToken)
    {
        if (await HeldAsync(plugin, subject, conversationId, imageId, cancellationToken) is not { } stored
            || !await store.KeepAsync(plugin, stored.Owner, imageId, cancellationToken))
            return false;

        events.Publish(plugin, subject, new ImageKeptFrame { ImageId = imageId, ConversationId = ConversationKeys.IdOf(subject, stored.ConversationId) });
        return true;
    }

    /// <summary>Deletes a picture at once; false when the person has none with this id.</summary>
    public async Task<bool> DiscardAsync(string plugin, string subject, string conversationId, string imageId, CancellationToken cancellationToken)
    {
        if (await HeldAsync(plugin, subject, conversationId, imageId, cancellationToken) is not { } stored
            || !await store.DiscardAsync(plugin, stored.Owner, imageId, cancellationToken))
            return false;

        events.Publish(plugin, subject, new ImageDiscardedFrame { ImageId = imageId, ConversationId = ConversationKeys.IdOf(subject, stored.ConversationId) });
        return true;
    }

    /// <summary>
    /// The picture <paramref name="imageId"/> when <paramref name="subject"/> holds it in the conversation or in one
    /// the conversation is branched from; otherwise null.
    /// </summary>
    public async Task<StoredImage?> HeldAsync(
        string plugin, string subject, string conversationId, string imageId, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(plugin, imageId, cancellationToken) is not { } stored || stored.Owner != ConversationKeys.ScopeOf(subject))
            return null;

        var key = ConversationKeys.Of(subject, conversationId);
        return stored.ConversationId == key
            || (await conversations.ListAncestorsAsync(plugin, key, cancellationToken)).Contains(stored.ConversationId)
                ? stored
                : null;
    }

    /// <summary>The pictures a conversation still holds, and those of the conversations it is branched from, oldest first.</summary>
    public async Task<ImageList> ListAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var owner = ConversationKeys.ScopeOf(subject);
        var key = ConversationKeys.Of(subject, conversationId);
        var held = new List<ConversationImage>();
        foreach (var home in (await conversations.ListAncestorsAsync(plugin, key, cancellationToken)).Append(key))
            foreach (var stored in await store.ListAsync(plugin, owner, home, cancellationToken))
                held.Add(ImageOf(stored, ConversationKeys.IdOf(subject, home)));

        return new ImageList { Images = [.. held.OrderBy(i => i.CreatedAt).ThenBy(i => i.Id, StringComparer.Ordinal)] };
    }

    /// <summary>Removes every undecided picture past its retention and tells the people they were drawn for.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var removed = await store.RemoveUndecidedBeforeAsync(clock.GetUtcNow() - options.Value.UndecidedRetention, cancellationToken);
        foreach (var gone in removed)
        {
            var subject = Uri.UnescapeDataString(gone.Owner);
            events.Publish(
                gone.Plugin, subject,
                new ImageDiscardedFrame { ImageId = gone.Id, ConversationId = ConversationKeys.IdOf(subject, gone.ConversationId) });
        }

        return removed.Count;
    }

    // ---- shapes -------------------------------------------------------------------------------

    /// <summary>A stored picture as the contract describes it.</summary>
    public ConversationImage ImageOf(StoredImage stored, string conversationId) => new()
    {
        Id = stored.Id,
        ConversationId = conversationId,
        State = stored.State == ImageDecisions.Kept ? ImageStates.Kept : ImageStates.Undecided,
        CreatedAt = stored.CreatedAt,
        ExpiresAt = stored.State == ImageDecisions.Kept ? null : stored.CreatedAt + options.Value.UndecidedRetention,
        Job = JsonSerializer.Deserialize(stored.Job, AgentContractsJsonContext.Default.ImageJobInfo) ?? new ImageJobInfo(),
        MimeType = stored.MimeType,
        Size = stored.Size,
    };

    private static ImageJobInfo InfoOf(ResolvedJob job) => new()
    {
        Preset = job.Preset, Prompt = job.Prompt, Width = job.Width, Height = job.Height,
        Seed = job.Seed, Steps = job.Steps, Cfg = job.Cfg,
    };

    private static string NewId() => "img_" + Guid.NewGuid().ToString("N");

    private static string Camel(string field) => field.Length == 0 ? field : char.ToLowerInvariant(field[0]) + field[1..];

    // ---- who is drawing -----------------------------------------------------------------------

    private bool TryEnter(ImageContext context)
    {
        lock (_gate)
        {
            var key = (context.Plugin, context.Subject);
            var held = _inFlight.GetValueOrDefault(key);
            if (held >= options.Value.MaxJobsPerPerson)
                return false;

            _inFlight[key] = held + 1;
            return true;
        }
    }

    /// <summary>Withdraws every job of the person's in the conversations whose id <paramref name="which"/> takes.</summary>
    internal void CancelAll(string plugin, string subject, Func<string, bool> which)
    {
        List<string> theirs;
        lock (_gate)
            theirs = [.. _running.Where(r => r.Value.Plugin == plugin && r.Value.Subject == subject && which(r.Value.ConversationId)).Select(r => r.Key)];
        foreach (var id in theirs)
            Cancel(plugin, subject, id);
    }

    private void Register(string imageId, ImageContext context, CancellationTokenSource cancel)
    {
        lock (_gate)
            _running[imageId] = new Running(context.Plugin, context.Subject, context.ConversationId, cancel);
    }

    private void Leave(string imageId, ImageContext context)
    {
        lock (_gate)
        {
            _running.Remove(imageId);
            var key = (context.Plugin, context.Subject);
            if (_inFlight.TryGetValue(key, out var held))
            {
                if (held <= 1)
                    _inFlight.Remove(key);
                else
                    _inFlight[key] = held - 1;
            }
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>Reports in the order the daemon sent, which <c>Progress&lt;T&gt;</c> does not promise.</summary>
    private sealed class InlineProgress(Action<VisionProgress> report) : IProgress<VisionProgress>
    {
        public void Report(VisionProgress value) => report(value);
    }
}
