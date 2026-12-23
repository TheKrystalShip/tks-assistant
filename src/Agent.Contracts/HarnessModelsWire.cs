namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// The jobs the assistant's models do, each named by what it does (`kgsm-docs/plans/model-jobs.md`): a model is the
/// language model, the embedding model, an image reader or generator, speech recognition, the voice, or a music
/// generator, and one model may do several.
/// </summary>
public static class ModelJobs
{
    public const string Language = "language";
    public const string Embedding = "embedding";
    public const string ImageReader = "image-reader";
    public const string ImageGenerator = "image-generator";
    public const string SpeechRecognition = "speech-recognition";
    public const string Voice = "voice";
    public const string MusicGenerator = "music-generator";

    /// <summary>Every job, in the order a page lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Language, Embedding, ImageReader, ImageGenerator, SpeechRecognition, Voice, MusicGenerator];
}

/// <summary>The plugins that fill a job besides a provider's own name.</summary>
public static class ModelPlugins
{
    /// <summary>Nothing fills the job: its feature is off.</summary>
    public const string None = "none";

    /// <summary>The language model fills it as well, with no model of its own: an image reader that is the language model.</summary>
    public const string LanguageModel = "language-model";

    /// <summary>The app the harness runs in fills it, with a model of its own (in-process harness).</summary>
    public const string Host = "host";
}

/// <summary>One job and what fills it.</summary>
public sealed record ModelJobStatus
{
    /// <summary>The job (<see cref="ModelJobs"/>).</summary>
    public string Job { get; set; } = "";

    /// <summary>
    /// What fills it: a provider (<c>llama.cpp</c>, <c>ollama</c>, <c>litert-lm</c>, <c>tks-vision</c>, <c>tks-voice</c>), or one
    /// of <see cref="ModelPlugins"/>.
    /// </summary>
    public string Plugin { get; set; } = ModelPlugins.None;

    /// <summary>The model's id where the plugin names one; absent otherwise.</summary>
    public string? Model { get; set; }

    /// <summary>Whether it can do its job now, as last measured; absent until measured.</summary>
    public bool? Available { get; set; }

    /// <summary>
    /// Why it cannot do its job, in an operator's words, when the harness knows ("needs 2,114 MiB; the card has 1,696 beside
    /// the resident models"); absent when it can, or when the reason is not known.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// For the embedding job: whether its model embeds pictures as well as text, so a picture is found by its own vector.
    /// Absent on every other job and where it is not known.
    /// </summary>
    public bool? Pictures { get; set; }
}

/// <summary>The answer to <c>GET /models</c>: every job, in <see cref="ModelJobs.All"/>'s order.</summary>
public sealed record ModelJobList
{
    public IReadOnlyList<ModelJobStatus> Jobs { get; set; } = [];

    /// <summary>How the card the models share is divided, as its broker last said; absent where there is no broker.</summary>
    public ModelCard? Card { get; set; }
}

/// <summary>The card the models share, as its broker (tks-gpu) divides it.</summary>
public sealed record ModelCard
{
    /// <summary>The memory the broker divides, in MiB; absent when it cannot read the card.</summary>
    public int? CapacityMiB { get; set; }

    /// <summary>The memory kept out of every grant, in MiB.</summary>
    public int HeadroomMiB { get; set; }

    /// <summary>Each model the broker knows, in its order.</summary>
    public IReadOnlyList<ModelCardTenant> Tenants { get; set; } = [];
}

/// <summary>One model's share of the card.</summary>
public sealed record ModelCardTenant
{
    /// <summary>The broker's name for it: <c>model-server</c>, <c>voice</c>, <c>vision</c>, <c>embedding</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// <c>resident</c>, always held; <c>lending</c>, held unless it is lent while nobody uses it; or <c>queued</c>, held
    /// while it works.
    /// </summary>
    public string Policy { get; set; } = "";

    /// <summary>What it needs: the reservation of a resident or lending model, a queued model's peak of one job.</summary>
    public int BudgetMiB { get; set; }

    /// <summary>What it holds now; 0 for a lending model whose memory is lent.</summary>
    public int HeldMiB { get; set; }
}
