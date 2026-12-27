using System.Globalization;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using NoTextEmbedder = TheKrystalShip.Embedding.NoTextEmbedder;

namespace TheKrystalShip.Harness.Models;

/// <summary>
/// The jobs the assistant's models do (<see cref="ModelJobs"/>) and what fills each in this harness: the language model's
/// provider; the host's embedder; the language model as the image reader, when it reads pictures, or the host's image
/// reader of its own when it gives one (<see cref="PictureReading"/>); <c>tks-vision</c> as
/// the image generator; <c>tks-voice</c> as speech recognition and the voice; nothing as the music generator. Each job is
/// reported as measured, or as unknown until it has been (`architecture/invariants.md`): a daemon that starts when asked
/// is never asked here. A job the app the harness runs in fills itself (<see cref="HostJobs"/>) is reported as the app
/// measured it.
/// </summary>
/// <remarks>
/// An operator names each job's plugin as <c>Models:&lt;job&gt;:Plugin</c>. A job has one plugin in this harness, so the
/// setting is held in place: naming that plugin is accepted, and naming any other refuses to start, so a choice that
/// cannot be honoured is never silently ignored (`kgsm-docs/plans/model-jobs.md`).
/// </remarks>
internal sealed class ModelJobCatalog
{
    private readonly IReadOnlyDictionary<string, ModelJobStatus> _host;
    private readonly ModelProfileSource _models;
    private readonly IBackendTopology _topology;
    private readonly ILlmImageInput _images;
    private readonly ITextEmbedder _embedder;
    private readonly PictureReading _pictures;
    private readonly SpeechService _speech;
    private readonly IReadOnlyDictionary<string, string> _plugins;
    private readonly ICardShare _card;
    private readonly string _drawingTenant;

    public ModelJobCatalog(
        IOptions<LlmBackendOptions> backend, IBackendTopology topology, ILlmImageInput images, ITextEmbedder embedder,
        IOptions<ImageOptions> imageOptions, SpeechService speech, IConfiguration configuration, PictureReading pictures,
        ICardShare card, ModelProfileSource models, HostJobs? host = null)
    {
        _card = card;
        _drawingTenant = imageOptions.Value.BrokerTenant;
        _pictures = pictures;
        _host = (host?.Jobs ?? []).Where(j => ModelJobs.All.Contains(j.Job)).ToDictionary(j => j.Job, StringComparer.Ordinal);
        _models = models;
        _topology = topology;
        _images = images;
        _embedder = embedder;
        _speech = speech;
        var speaking = speech.Snapshot().Enabled ? "tks-voice" : ModelPlugins.None;
        var plugins = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ModelJobs.Language] = ProviderName(backend.Value.Provider),
            [ModelJobs.Embedding] = embedder is NoTextEmbedder ? ModelPlugins.None : ModelPlugins.Host,
            [ModelJobs.ImageReader] = ModelPlugins.LanguageModel,
            [ModelJobs.ImageGenerator] = imageOptions.Value.Enabled ? "tks-vision" : ModelPlugins.None,
            [ModelJobs.SpeechRecognition] = speaking,
            [ModelJobs.Voice] = speaking,
            [ModelJobs.MusicGenerator] = ModelPlugins.None,
        };
        foreach (var (job, status) in _host)
            plugins[job] = status.Plugin;
        _plugins = plugins;

        foreach (var job in ModelJobs.All)
        {
            var named = configuration[$"Models:{job}:Plugin"];
            if (!string.IsNullOrWhiteSpace(named) && !string.Equals(named, _plugins[job], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Models:{job}:Plugin is '{named}', but this harness fills the {job} job only with '{_plugins[job]}'.");
        }
    }

    /// <summary>Every job, what fills it and whether it can do its job now.</summary>
    public async Task<ModelJobList> ListAsync(CancellationToken cancellationToken)
    {
        var languageRead = _topology.LastReadAt is not null;
        var languageModel = _models.Current.Id;
        var reads = await _images.GetAsync(cancellationToken);
        var speech = _speech.Snapshot();
        var embedding = _embedder.Model;
        var card = await _card.ReadAsync(cancellationToken);

        ModelJobStatus Job(string job, string? model, bool? available) =>
            new() { Job = job, Plugin = _plugins[job], Model = model, Available = available };

        ModelJobStatus Hosted(ModelJobStatus own) => _host.TryGetValue(own.Job, out var host) ? host : own;

        return new ModelJobList
        {
            Jobs =
            [
                .. new[]
                {
                Job(ModelJobs.Language, languageModel, languageRead ? true : null),
                Job(ModelJobs.Embedding, embedding, _plugins[ModelJobs.Embedding] == ModelPlugins.None ? false : embedding is not null)
                    with { Pictures = embedding is null ? null : _embedder.EmbedsPictures },
                // The person may switch readers while the harness runs: the reader stands as it is now.
                _pictures.ReaderModel is { } reader
                    ? new ModelJobStatus { Job = ModelJobs.ImageReader, Plugin = ModelPlugins.Host, Model = reader, Available = true }
                    : new ModelJobStatus
                    {
                        Job = ModelJobs.ImageReader, Plugin = ModelPlugins.LanguageModel, Model = languageModel,
                        Available = languageRead ? reads.Accepted : null,
                    },
                DrawingJob(card),
                Job(ModelJobs.SpeechRecognition, null, speech.Enabled ? speech.Hearing : false),
                Job(ModelJobs.Voice, speech.Voice, speech.Enabled ? speech.Speaking : false),
                Job(ModelJobs.MusicGenerator, null, false),
                }.Select(Hosted),
            ],
            Card = card is null
                ? null
                : new ModelCard
                {
                    CapacityMiB = card.CapacityMiB,
                    HeadroomMiB = card.HeadroomMiB,
                    Tenants = [.. card.Tenants.Select(t => new ModelCardTenant { Id = t.Id, Policy = t.Policy, BudgetMiB = t.BudgetMiB, HeldMiB = t.HeldMiB })],
                },
        };
    }

    // The image generator's daemon starts when asked, so it is never asked here; whether its job fits beside the resident
    // models is the broker's to say, with the two figures that decide it.
    private ModelJobStatus DrawingJob(CardState? card)
    {
        var job = new ModelJobStatus { Job = ModelJobs.ImageGenerator, Plugin = _plugins[ModelJobs.ImageGenerator] };
        if (job.Plugin == ModelPlugins.None)
            return job with { Available = false };
        if (card?.Fits(_drawingTenant) == false && card.Tenants.First(t => t.Id == _drawingTenant) is var drawing)
            return job with
            {
                Available = false,
                Reason = string.Create(
                    CultureInfo.InvariantCulture, $"Needs {drawing.BudgetMiB:N0} MiB; the card has {card.RoomMiB:N0} beside the models it always holds."),
            };
        return job;
    }

    private static string ProviderName(LlmProvider provider) => provider switch
    {
        LlmProvider.LlamaCpp => "llama.cpp",
        LlmProvider.Ollama => "ollama",
        LlmProvider.LiteRtLm => "litert-lm",
        _ => provider.ToString().ToLowerInvariant(),
    };
}

/// <summary>The jobs the app the harness runs in fills itself, as it measured them when it opened the harness.</summary>
public sealed record HostJobs(IReadOnlyList<ModelJobStatus> Jobs);
