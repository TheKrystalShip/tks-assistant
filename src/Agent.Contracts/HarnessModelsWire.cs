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
}

/// <summary>The answer to <c>GET /models</c>: every job, in <see cref="ModelJobs.All"/>'s order.</summary>
public sealed record ModelJobList
{
    public IReadOnlyList<ModelJobStatus> Jobs { get; set; } = [];
}
