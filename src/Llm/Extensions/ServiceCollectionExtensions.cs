using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Extensions;

/// <summary>
/// Registration helpers for the local-LLM stack.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the LLM client for the configured backend, the scheduler in front of it, the durable
    /// SQLite conversation store, and the agent loop. Options are bound from the configuration
    /// sections "Llm" (with "Llm:LlamaCpp", "Llm:Scheduler" and "Llm:Context"), "Conversation", and "LlmAgent".
    ///
    /// <c>Llm:Provider</c> selects which inference engine answers — Ollama, llama.cpp, or LiteRT-LM in the
    /// host's process (the host registers its <see cref="ILiteRtLmEngine"/>). It is the
    /// only place the choice appears: the agent loop and the compactor reach the model through
    /// <see cref="IBackendScheduler"/>, which sees <see cref="ILlmClient"/> and nothing below it.
    ///
    /// The host MUST additionally register an <see cref="IToolDispatcher"/>
    /// (the application's tool implementations); the agent depends on it. Tools,
    /// system prompt, and reply review are supplied per turn via
    /// <see cref="Models.AgentTurn"/>.
    /// </summary>
    public static IServiceCollection AddLocalLlm(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var backendSection = configuration.GetSection(LlmBackendOptions.Section);

        services.Configure<LlmBackendOptions>(backendSection);
        services.Configure<LlamaCppOptions>(configuration.GetSection(LlamaCppOptions.Section));
        services.Configure<SchedulerOptions>(configuration.GetSection(SchedulerOptions.Section));
        services.Configure<ConversationOptions>(configuration.GetSection(ConversationOptions.Section));
        services.Configure<MemoryOptions>(configuration.GetSection(MemoryOptions.Section));
        services.Configure<PersonOptions>(configuration.GetSection(PersonOptions.Section));
        services.Configure<LlmAgentOptions>(configuration.GetSection(LlmAgentOptions.Section));
        services.Configure<ContextOptions>(configuration.GetSection(ContextOptions.Section));
        services.Configure<ToolOptions>(configuration.GetSection(ToolOptions.Section));

        // Read once at registration: a backend swap is a restart, and resolving it per request
        // would mean holding two clients open against two servers to no purpose.
        var provider = backendSection.GetValue("Provider", LlmProvider.LlamaCpp);

        switch (provider)
        {
            case LlmProvider.Ollama:
                services.AddSingleton<ILlmClient, OllamaLlmClient>();
                services.AddSingleton<ILlmContextWindow, ConfiguredContextWindow>();
                // No slots to address and no restart to detect: requests are admitted by concurrency.
                services.AddSingleton<IBackendTopology, NoSlotsTopology>();
                services.AddSingleton<ILlmImageInput, NoImageInput>();
                services.AddSingleton<ILlmTokenCounter, NoTokenCounter>();
                services.AddSingleton(BackendMechanisms.None);
                services.AddSingleton<IModelDetector, NoModelDetector>();
                break;
            case LlmProvider.LiteRtLm:
                // The host registers the engine; the conversation it keeps is the cache, so there are no
                // slots, and requests take their turn one at a time (Llm:Scheduler:Concurrency).
                services.AddSingleton<LiteRtLmHeld>();
                services.AddSingleton<LiteRtLmClient>();
                services.AddSingleton<ILlmClient>(sp => sp.GetRequiredService<LiteRtLmClient>());
                services.AddSingleton<ILlmContextWindow, ConfiguredContextWindow>();
                services.AddSingleton<IBackendTopology, NoSlotsTopology>();
                services.AddSingleton<ILlmImageInput, LiteRtLmImageInput>();
                services.AddSingleton<ILlmTokenCounter, LiteRtLmTokenCounter>();
                services.AddSingleton(BackendMechanisms.None);
                services.AddSingleton<IModelDetector, NoModelDetector>();
                break;
            default:
                services.AddSingleton<ILlmClient, LlamaCppLlmClient>();
                // The server's own per-slot figure and slot count, not the configured ones: see
                // LlamaCppContextWindow. One object answers both questions, so one poll serves both.
                services.AddSingleton<LlamaCppContextWindow>();
                services.AddSingleton<ILlmContextWindow>(sp => sp.GetRequiredService<LlamaCppContextWindow>());
                services.AddSingleton<IBackendTopology>(sp => sp.GetRequiredService<LlamaCppContextWindow>());
                services.AddSingleton<ILlmImageInput, LlamaCppImageInput>();
                services.AddSingleton<ILlmTokenCounter, LlamaCppTokenCounter>();
                // Logit bias bars a family's tokens, /apply-template renders the probe that detects the family, and
                // reasoning_content carries a tool round's reasoning back.
                services.AddSingleton(new BackendMechanisms(LogitBias: true, TemplateProbe: true, ReasoningContent: true));
                services.AddSingleton<IModelDetector, LlamaCppModelDetector>();
                break;
        }

        // The model profile: the declared family resolved once, which every value that varies by model is read
        // from, and the check of the served model against it. Schema projections are registered by name, and a
        // profile or a host's Llm:Profile:<backend>:SchemaProjection selects one; a host adds its own beside these.
        services.AddSingleton<ISchemaProjection>(PassthroughSchemaProjection.Instance);
        services.AddSingleton<ISchemaProjection>(Gemma4NativeSchemaProjection.Instance);
        services.TryAddSingleton<ModelProfileSource>();
        services.TryAddSingleton<ModelIdentity>();

        // The server is always there, unless the host registers what stops it and brings it back.
        services.TryAddSingleton<IBackendPresence>(AlwaysPresent.Instance);

        // A server that holds one of several models at a time: what puts a turn's in use stands before what says that the
        // server is there.
        if (provider == LlmProvider.LlamaCpp && backendSection.GetSection(nameof(LlmBackendOptions.Choices)).GetChildren().Any())
        {
            var server = services.Last(d => d.ServiceType == typeof(IBackendPresence));
            services.Remove(server);
            services.AddSingleton<IModelLoader, LlamaCppModels>();
            services.AddSingleton<IBackendPresence>(sp => new ModelSwitch(
                (IBackendPresence)(server.ImplementationInstance ?? server.ImplementationFactory!(sp)), sp.GetRequiredService<IModelLoader>(),
                sp.GetRequiredService<ModelProfileSource>(), sp.GetRequiredService<ILogger<ModelSwitch>>(), sp.GetService<TimeProvider>()));
        }

        // The loop and the compactor reach the model through the scheduler, which owns which slot a
        // request runs on and when.
        services.AddSingleton<IBackendScheduler, BackendScheduler>();

        // The canonical conversation history: SQLite-backed, append-only (per-turn deltas + checkpoints).
        // It is BOTH the model's continuity memory AND the durable record mined for self-improvement —
        // one log, never trimmed. Path comes from ConversationOptions.DatabasePath (a host points it at
        // its state dir). The agent loop writes turns here, and the files attached to them are kept in the
        // same database, so one object answers for both.
        services.AddSingleton<SqliteConversationStore>();
        services.AddSingleton<IConversationStore>(sp => sp.GetRequiredService<SqliteConversationStore>());
        services.AddSingleton<IAttachmentStore>(sp => sp.GetRequiredService<SqliteConversationStore>());
        services.AddSingleton<IImageStore, SqliteImageStore>();

        // Durable memory: what was written down in one conversation and is read back in later ones.
        // Separate from the conversation store because it is keyed to a PERSON rather than to a
        // conversation, and shares that store's database file — one file is this assistant's state.
        services.AddSingleton<IMemoryStore, SqliteMemoryStore>();
        // The person's profile and situations: keyed to the person as memory is, in the same file.
        services.AddSingleton<IPersonStore, SqlitePersonStore>();
        services.AddSingleton<IApprovalStore, SqliteApprovalStore>();
        // The conversations' monitors, in the same file.
        services.AddSingleton<IMonitorStore, SqliteMonitorStore>();
        // The operators' switches of each agent's tools, in the same file.
        services.AddSingleton<IToolSwitchStore, SqliteToolSwitchStore>();
        services.AddSingleton<IHookStore, SqliteHookStore>();

        // The pre-flight budget: a per-family token estimate learned from the backend's reported prompt
        // sizes, and the fitter that keeps a request inside its slot's window.
        services.AddSingleton<ICalibrationStore, SqliteCalibrationStore>();
        services.AddSingleton<TokenCalibration>();
        services.AddSingleton<ContextFitter>();

        // The image reader is the language model unless the host gives one of its own.
        services.TryAddSingleton<ILlmImageReader, NoImageReader>();
        services.AddSingleton<PictureReading>();
        services.AddSingleton<ILlmAgent, LlmAgent>();
        // The language model answers a turn unless the host has something else do it.
        services.TryAddSingleton<ITurnRunner>(sp => sp.GetRequiredService<ILlmAgent>());
        services.AddSingleton<IConversationCompactor, ConversationCompactor>();

        return services;
    }
}
