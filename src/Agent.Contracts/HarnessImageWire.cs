namespace TheKrystalShip.Agent.Contracts;

// Generated pictures. The harness draws them on request (the model's `generate_image` call or the person's
// form), keeps them with the conversation, and tells every surface how a job is going. A picture is the
// person's to keep or discard; one they leave undecided is removed after a while.

/// <summary>
/// What a person may be given by the harness beyond chatting, as the tokens a marked person route requires
/// (<see cref="PersonRoute.Capability"/>); on a turn it is a rule of <see cref="TurnRequest.Rules"/>.
/// </summary>
public static class HarnessCapabilities
{
    /// <summary>Drawing pictures: the routes that submit a job, and the <c>generate_image</c> rule of a turn.</summary>
    public const string Images = "images";

    /// <summary>Syncing the person's stores with a second harness of theirs: the <c>/people/{subject}/sync/{store}</c> routes.</summary>
    public const string Sync = "sync";
}

/// <summary>The shapes a picture is asked for in, in <see cref="ImageJobBody.Aspect"/>.</summary>
public static class ImageAspects
{
    /// <summary>As wide as it is tall.</summary>
    public const string Square = "square";

    /// <summary>Wider than it is tall.</summary>
    public const string Landscape = "landscape";

    /// <summary>Taller than it is wide.</summary>
    public const string Portrait = "portrait";
}

/// <summary>The states of a picture the harness holds (<see cref="ConversationImage.State"/>).</summary>
public static class ImageStates
{
    /// <summary>The person has not chosen; it is removed when <see cref="ConversationImage.ExpiresAt"/> passes.</summary>
    public const string Undecided = "undecided";

    /// <summary>The person kept it; it lasts as long as the conversation does.</summary>
    public const string Kept = "kept";
}

/// <summary>Why a job produced no picture (<see cref="ImageFailedFrame.Reason"/>).</summary>
public static class ImageFailures
{
    /// <summary>The job breaks a bound; the message says which.</summary>
    public const string InvalidJob = "invalid-job";

    /// <summary>No preset has the id the job names.</summary>
    public const string UnknownPreset = "unknown-preset";

    /// <summary>Too many jobs already wait, or the person has too many running.</summary>
    public const string Busy = "busy";

    /// <summary>This host draws no pictures, or its daemon did not answer.</summary>
    public const string Unavailable = "unavailable";

    /// <summary>The card could not hold the job, or the image program failed.</summary>
    public const string Failed = "failed";

    /// <summary>The person withdrew the job, or the turn that asked for it ended.</summary>
    public const string Cancelled = "cancelled";
}

/// <summary>A picture asked for: the model's call and the form's submit are the same shape.</summary>
public sealed record ImageJobBody
{
    /// <summary>The preset's id, or absent for the host's first.</summary>
    public string? Preset { get; set; }

    /// <summary>What to draw.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>One of <see cref="ImageAspects"/>; absent for the preset's square. Not given with a size.</summary>
    public string? Aspect { get; set; }

    /// <summary>The width in pixels, given together with <see cref="Height"/>.</summary>
    public int? Width { get; set; }

    /// <summary>The height in pixels, given together with <see cref="Width"/>.</summary>
    public int? Height { get; set; }

    /// <summary>The seed, or absent to draw one. The same seed with the same job draws the same picture.</summary>
    public long? Seed { get; set; }

    /// <summary>Sampling steps, or absent for the preset's.</summary>
    public int? Steps { get; set; }

    /// <summary>How closely the sampler follows the prompt, or absent for the preset's.</summary>
    public double? Cfg { get; set; }
}

/// <summary>A job with every choice made: what was drawn.</summary>
public sealed record ImageJobInfo
{
    public string Preset { get; set; } = "";

    public string Prompt { get; set; } = "";

    public int Width { get; set; }

    public int Height { get; set; }

    public long Seed { get; set; }

    public int Steps { get; set; }

    public double Cfg { get; set; }
}

/// <summary>A picture the harness holds for a conversation, without its bytes (<c>GET</c> the image route for those).</summary>
public sealed record ConversationImage
{
    /// <summary>The picture's id, and the id of the job that drew it.</summary>
    public string Id { get; set; } = "";

    /// <summary>The plugin's id for the conversation it belongs to.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="ImageStates"/>.</summary>
    public string State { get; set; } = ImageStates.Undecided;

    /// <summary>When it was drawn.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When an undecided picture is removed; absent once it is kept.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The job as it was run.</summary>
    public ImageJobInfo Job { get; set; } = new();

    /// <summary>The bytes' media type.</summary>
    public string MimeType { get; set; } = "image/png";

    /// <summary>The size of the bytes.</summary>
    public long Size { get; set; }
}

/// <summary>A width and a height in pixels.</summary>
public sealed record ImageSize
{
    public int Width { get; set; }

    public int Height { get; set; }
}

/// <summary>A style a job may name, with what a form needs to offer it.</summary>
public sealed record ImagePreset
{
    public string Id { get; set; } = "";

    /// <summary>What to call it to a person.</summary>
    public string Label { get; set; } = "";

    public ImageSize Square { get; set; } = new();

    public ImageSize Landscape { get; set; } = new();

    public ImageSize Portrait { get; set; } = new();

    /// <summary>The most pixels a picture of this preset may have.</summary>
    public int MaxPixels { get; set; }

    public int DefaultSteps { get; set; }

    public double DefaultCfg { get; set; }
}

/// <summary>The bounds every job is held to, whatever its preset.</summary>
public sealed record ImageLimits
{
    public int MaxPromptLength { get; set; }

    public int MinSteps { get; set; }

    public int MaxSteps { get; set; }

    public double MinCfg { get; set; }

    public double MaxCfg { get; set; }

    public int MinSide { get; set; }

    public int MaxSide { get; set; }

    /// <summary>Every side is a multiple of this.</summary>
    public int SideMultiple { get; set; }

    public long MaxSeed { get; set; }

    /// <summary>How many jobs one person may have waiting or drawing at once; a form holds its submit off at that count.</summary>
    public int MaxJobs { get; set; }
}

/// <summary>The answer to <c>GET /people/{subject}/images/presets</c>.</summary>
public sealed record ImagePresets
{
    /// <summary>Whether this host draws pictures now: false when it has no daemon, or the daemon did not answer.</summary>
    public bool Available { get; set; }

    /// <summary>The presets a job may name, the first being the default; empty when not available.</summary>
    public IReadOnlyList<ImagePreset> Presets { get; set; } = [];

    /// <summary>The bounds of a job.</summary>
    public ImageLimits Limits { get; set; } = new();

    /// <summary>How many days an undecided picture lasts.</summary>
    public int UndecidedDays { get; set; }
}

/// <summary>The body of <c>POST /people/{subject}/images</c>: a job the person submitted, for a conversation.</summary>
public sealed record ImageRequest
{
    /// <summary>The plugin's id for the conversation the picture belongs to.</summary>
    public string ConversationId { get; set; } = "";

    public ImageJobBody Job { get; set; } = new();
}

/// <summary>The answer to a submitted job: it is accepted and runs. The picture arrives as an <c>image.ready</c> frame.</summary>
public sealed record ImageAccepted
{
    /// <summary>The picture's id: what its frames and its other routes name.</summary>
    public string ImageId { get; set; } = "";
}

/// <summary>The answer to <c>GET /people/{subject}/conversations/{id}/images</c>: the pictures the conversation still holds, oldest first.</summary>
public sealed record ImageList
{
    public IReadOnlyList<ConversationImage> Images { get; set; } = [];
}

/// <summary>
/// <c>image.queued</c> — a job waits for the card, or for the daemon's queue. Sent when it is queued and
/// whenever its place changes.
/// </summary>
public sealed record ImageQueuedFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageQueued;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>1 for the next to run.</summary>
    public int Place { get; set; }
}

/// <summary>
/// <c>image.progress</c> — a job has its turn. <see cref="Step"/> 0 means the models are loading;
/// otherwise the sampler is at this step of <see cref="Of"/>.
/// </summary>
public sealed record ImageProgressFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageProgress;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public int Step { get; set; }

    public int Of { get; set; }
}

/// <summary><c>image.ready</c> — the picture is drawn and kept, undecided.</summary>
public sealed record ImageReadyFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageReady;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public ConversationImage Image { get; set; } = new();
}

/// <summary><c>image.failed</c> — the job produced no picture.</summary>
public sealed record ImageFailedFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageFailed;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="ImageFailures"/>.</summary>
    public string Reason { get; set; } = "";

    /// <summary>What happened, in words for the person.</summary>
    public string Message { get; set; } = "";
}

/// <summary><c>image.kept</c> — the person kept a picture, on this surface or another.</summary>
public sealed record ImageKeptFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageKept;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";
}

/// <summary><c>image.discarded</c> — a picture was deleted: the person discarded it, or its time ran out.</summary>
public sealed record ImageDiscardedFrame : HarnessFrame
{
    public override string Type => FrameTypes.ImageDiscarded;

    public string ImageId { get; set; } = "";

    public string ConversationId { get; set; } = "";
}
