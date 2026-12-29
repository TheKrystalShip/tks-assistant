using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Harness.Events;
using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Subagents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Prompts;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using NoTextEmbedder = TheKrystalShip.Embedding.NoTextEmbedder;
using EmbeddingEngine = TheKrystalShip.Embedding.EmbeddingEngine;
using EmbeddingOptions = TheKrystalShip.Embedding.EmbeddingOptions;
using ItemKinds = TheKrystalShip.Embedding.ItemKinds;
using FileSystemSource = TheKrystalShip.Embedding.FileSystemSource;
using SqliteConnectionFactory = TheKrystalShip.Embedding.SqliteConnectionFactory;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness;

/// <summary>The harness's services, for a host to serve over a transport or call in process.</summary>
public static class HarnessCoreServices
{
    /// <summary>
    /// For an app that runs its agent's tools itself: what the turns ask of it waits until it is taken
    /// (<see cref="LocalHarness.NextCallsAsync"/>).
    /// </summary>
    public static IServiceCollection AddHostCalls(this IServiceCollection services) =>
        services.AddSingleton(sp => new HostCalls(sp.GetRequiredService<TurnManager>()));

    /// <summary>
    /// Registers the harness: the model stack under it, profiles, the base prompt, turns, tools, memory
    /// and conversations. Speech and pictures answer with an absence unless the host registers a backend
    /// for them first. The host supplies logging and an <c>IHostApplicationLifetime</c>.
    /// </summary>
    public static IServiceCollection AddHarnessCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HarnessOptions>(_ => Shell.ShellOptions.CheckAsk(configuration.GetSection(HarnessOptions.Section)));
        services.Configure<HarnessOptions>(configuration.GetSection(HarnessOptions.Section));

        services.Configure<SpeechOptions>(configuration.GetSection(SpeechOptions.Section));
        services.TryAddSingleton<ISpeechBackend, NoSpeechBackend>();
        services.AddSingleton<SpeechService>();

        services.Configure<ImageOptions>(configuration.GetSection(ImageOptions.Section));
        services.TryAddSingleton<IImageBackend, NoImageBackend>();
        services.AddSingleton<ImageService>();

        // The model stack: the scheduler, the conversation and memory stores, the loop. The loop wants a
        // dispatcher registered; every turn brings its own, so this one only refuses.
        services.AddLocalLlm(configuration);
        // Forgetting an entry also rewrites what the person's conversations were shown of it and settles its reminder, through its index.
        services.AddSingleton<IMemoryStore>(sp => new SqliteMemoryStore(
            sp.GetRequiredService<IOptions<ConversationOptions>>(), sp.GetService<TimeProvider>(), sp.GetRequiredService<MemoryIndex>()));
        services.AddSingleton<IToolDispatcher, NoToolsOutsideATurn>();

        // Every clock the harness reads is this one: the system's, or the instant Harness:FixedTime names.
        services.TryAddSingleton(sp => FixedClock.For(sp.GetRequiredService<IOptions<HarnessOptions>>().Value.FixedTime));
        services.AddSingleton<BaseToolCatalog>();
        services.AddSingleton<PromptComposer>();
        // The operators' switches of each agent's tools, applied to every profile the registry registers.
        services.AddSingleton(sp => new ToolSwitches(
            sp.GetRequiredService<IOptions<HarnessOptions>>(), sp.GetService<TheKrystalShip.Llm.Interfaces.IToolSwitchStore>()));
        services.AddSingleton<Knowledge.KnowledgeFloorCheck>();
        services.AddSingleton<ProfileRegistry>();
        services.AddSingleton<ProfileWarmer>();
        services.AddSingleton(sp => new Hooks.HookBook(
            sp.GetRequiredService<ProfileRegistry>(), sp.GetRequiredService<BaseToolCatalog>(), sp.GetRequiredService<IOptions<HarnessOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Hooks.HookScripts>(), sp.GetService<IHookStore>()));
        services.AddSingleton<Hooks.HookScripts>();
        services.AddSingleton<PageFetcher>();
        services.Configure<WebSearchOptions>(configuration.GetSection(WebSearchOptions.Section));
        services.AddSingleton<HarnessState>();
        services.AddSingleton<WebSearchBudget>();
        services.AddSingleton<WebSearchClient>();
        services.AddSingleton<UsageLedger>();
        services.AddSingleton<PersonKnowledge>();
        services.TryAddSingleton<ITextEmbedder, NoTextEmbedder>();
        services.TryAddSingleton<ICardShare, NoCardShare>();
        // tks-embedding's engine holds the memory's index, in the conversation database beside the entries it indexes.
        services.AddSingleton(sp => new EmbeddingEngine(
            new SqliteConnectionFactory(ConversationDatabase.PathOf(sp.GetRequiredService<IOptions<ConversationOptions>>().Value)),
            sp.GetRequiredService<ITextEmbedder>() is NoTextEmbedder ? null : sp.GetRequiredService<ITextEmbedder>(),
            EngineOptions(sp.GetRequiredService<IOptions<HarnessOptions>>().Value),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetService<Knowledge.IKnowledgeSources>() is { } host
                ? spec => host.SourceOf(spec) ?? new FileSystemSource(spec)
                : null));
        // The turns of the past conversations stand in the same engine; the conversation and the memory stores keep them in step.
        services.AddSingleton<Past.PastIndex>();
        services.AddSingleton<ITurnIndex>(sp => sp.GetRequiredService<Past.PastIndex>());
        services.AddSingleton<Past.PastSearch>();
        services.AddSingleton<Past.ForgetWish>();
        services.AddSingleton<Past.PastRunner>();
        services.AddSingleton<MemoryIndex>();
        services.AddSingleton<IMemoryFinder>(sp => sp.GetRequiredService<MemorySearch>());
        // The move of a database the harness searched itself runs once, before the memory is first searched.
        services.AddSingleton(sp =>
        {
            var memories = sp.GetRequiredService<IMemoryStore>();
            var engine = sp.GetRequiredService<EmbeddingEngine>();
            MemoryIndexMove.Run(
                ConversationDatabase.PathOf(sp.GetRequiredService<IOptions<ConversationOptions>>().Value), memories, engine,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MemoryIndexMove)));
            return new MemorySearch(memories, engine);
        });
        services.AddSingleton<MemoryMatches>();
        services.AddSingleton<Knowledge.KnowledgeMarks>();
        services.AddSingleton<Knowledge.PictureDescriber>();
        services.AddSingleton<Knowledge.KnowledgeRunner>();
        services.AddSingleton(sp => new Knowledge.PersonFiles(
            sp.GetRequiredService<EmbeddingEngine>(), sp.GetRequiredService<Knowledge.AgentKnowledge>(), sp.GetRequiredService<Knowledge.KnowledgeRunner>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<Knowledge.PersonFiles>>()));
        // The agents' knowledge: the engine's collections and the agent's folder. The confirmed sections of an earlier
        // version move into documents once, before the knowledge is first used.
        services.AddSingleton(sp =>
        {
            var host = sp.GetService<Knowledge.IKnowledgeSources>();
            var knowledge = new Knowledge.AgentKnowledge(
                sp.GetRequiredService<EmbeddingEngine>(), sp.GetRequiredService<HarnessState>(), sp.GetRequiredService<Knowledge.KnowledgeMarks>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<Knowledge.AgentKnowledge>>(), host,
                sp.GetRequiredService<IOptions<HarnessOptions>>().Value.PersonFiles);
            Knowledge.KnowledgeMove.Run(
                sp.GetRequiredService<HarnessState>().DatabasePath, sp.GetRequiredService<IMemoryStore>(), knowledge,
                sp.GetRequiredService<Knowledge.KnowledgeMarks>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Knowledge.KnowledgeMove)));
            return knowledge;
        });
        services.AddSingleton<TurnReminder>();
        services.AddSingleton<TurnZone>();
        services.AddSingleton<PersonEvents>();
        services.AddSingleton<InboxStore>();
        services.AddSingleton<NoticeStore>();
        services.AddSingleton<NoticeBook>();
        services.AddSingleton<OutdatedLines>();
        services.AddSingleton<MemoryReview>();
        services.AddSingleton<WayReview>();
        services.AddSingleton<TurnManager>();
        services.AddSingleton(sp => new SubagentBook(
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<PersonEvents>(),
            sp.GetRequiredService<TurnManager>(),
            sp.GetRequiredService<ProfileRegistry>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SubagentBook>>()));
        services.AddSingleton<Shell.ShellSecrets>();
        services.AddSingleton<Shell.ShellBook>();
        services.AddSingleton(sp => new Monitors.MonitorBook(
            sp.GetRequiredService<IMonitorStore>(),
            sp.GetRequiredService<TurnManager>(),
            sp.GetRequiredService<ProfileRegistry>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<HarnessOptions>>(),
            sp.GetRequiredService<ILogger<Monitors.MonitorBook>>(),
            sp.GetService<IAgentAccess>(),
            sp.GetService<IAgentEvents>(),
            sp.GetRequiredService<PersonEvents>(),
            sp.GetService<IAgentTools>()));
        services.AddSingleton<ContextBreakdowns>();
        services.AddSingleton<ConversationWarmer>();
        services.AddSingleton(sp => new MemoryReading(
            sp.GetRequiredService<ILlmAgent>(), sp.GetRequiredService<IMemoryStore>(), sp.GetRequiredService<PictureReading>(),
            sp.GetRequiredService<IOptions<Llm.Conversation.MemoryOptions>>(), sp.GetRequiredService<TurnZone>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<PageBook>(), sp.GetRequiredService<IOptions<HarnessOptions>>()));
        services.AddSingleton<MemoryProposals>();
        services.AddSingleton<Conversations.OutsideSessions>();
        services.AddSingleton(sp =>
        {
            // Its table has to be there for what erases it.
            _ = sp.GetRequiredService<Conversations.OutsideSessions>();
            return new Holdings.HoldingsStore(sp.GetRequiredService<HarnessState>(), sp.GetRequiredService<MemoryIndex>(), sp.GetRequiredService<Past.PastIndex>());
        });
        services.AddSingleton(sp => new PageBook(
            sp.GetRequiredService<IMemoryStore>(), sp.GetRequiredService<NoticeBook>(), sp.GetRequiredService<Holdings.HoldingsStore>(),
            sp.GetRequiredService<IOptions<Llm.Conversation.MemoryOptions>>(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<Holdings.IHoldingRules>()));
        services.AddSingleton(sp => new ModelJobCatalog(
            sp.GetRequiredService<IOptions<LlmBackendOptions>>(), sp.GetRequiredService<IBackendTopology>(),
            sp.GetRequiredService<ILlmImageInput>(), sp.GetRequiredService<ITextEmbedder>(),
            sp.GetRequiredService<IOptions<ImageOptions>>(), sp.GetRequiredService<SpeechService>(), configuration,
            sp.GetRequiredService<PictureReading>(), sp.GetRequiredService<ICardShare>(),
            sp.GetRequiredService<ModelProfileSource>(), sp.GetService<HostJobs>()));
        services.AddSingleton(sp => new LocalHarness(
            sp.GetRequiredService<ProfileRegistry>(),
            sp.GetRequiredService<ProfileWarmer>(),
            sp.GetRequiredService<TurnManager>(),
            sp.GetRequiredService<IAttachmentStore>(),
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<PictureReading>(),
            sp.GetRequiredService<TokenCalibration>(),
            sp.GetRequiredService<IConversationCompactor>(),
            sp.GetRequiredService<PersonEvents>(),
            sp.GetRequiredService<IMemoryStore>(),
            sp.GetRequiredService<IOptions<Llm.Conversation.MemoryOptions>>(),
            sp.GetRequiredService<IApprovalStore>(),
            sp.GetRequiredService<IPersonStore>(),
            sp.GetRequiredService<PersonKnowledge>(),
            sp.GetRequiredService<IOptions<Llm.Conversation.PersonOptions>>(),
            sp.GetRequiredService<IOptions<HarnessOptions>>(),
            sp.GetRequiredService<IOptions<LlmBackendOptions>>(),
            sp.GetRequiredService<ModelProfileSource>(),
            sp.GetRequiredService<SubagentBook>(),
            sp.GetRequiredService<NoticeBook>(),
            sp.GetRequiredService<ILogger<LocalHarness>>(),
            sp.GetRequiredService<ContextBreakdowns>(),
            sp.GetRequiredService<ConversationWarmer>(),
            sp.GetRequiredService<MemoryReading>(),
            sp.GetRequiredService<MemoryProposals>(),
            sp.GetRequiredService<ModelJobCatalog>(),
            sp.GetRequiredService<Knowledge.KnowledgeRunner>(),
            sp.GetService<IAgentTools>(),
            sp.GetRequiredService<Shell.ShellBook>(),
            sp.GetRequiredService<Holdings.HoldingsStore>(),
            sp.GetService<Holdings.IHoldingRules>(),
            sp.GetRequiredService<ImageService>(),
            sp.GetRequiredService<Past.PastIndex>(),
            sp.GetRequiredService<Past.PastRunner>(),
            sp.GetService<HostCalls>(),
            // The desk acts through the harness, which gives it to a connection when one speaks.
            () => sp.GetRequiredService<Voice.VoiceDesk>()));
        services.AddSingleton<Voice.VoiceSessions>();
        services.AddSingleton(sp => new Voice.VoiceDesk(
            sp.GetRequiredService<LocalHarness>(), sp.GetRequiredService<TurnManager>(), sp.GetRequiredService<ProfileRegistry>(),
            sp.GetRequiredService<IConversationStore>(), sp.GetRequiredService<Voice.VoiceSessions>(),
            sp.GetRequiredService<SpeechService>(), sp.GetRequiredService<IOptions<HarnessOptions>>()));
        services.AddSingleton(sp => new ToolSwitchBook(
            sp.GetRequiredService<ProfileRegistry>(), sp.GetRequiredService<ToolSwitches>(), sp.GetRequiredService<BaseToolCatalog>(),
            sp.GetRequiredService<LocalHarness>(), sp.GetRequiredService<IMonitorStore>(),
            sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    // The engine's settings from the harness's: the deployment's own floors, each for whatever model it runs.
    private static EmbeddingOptions EngineOptions(HarnessOptions options)
    {
        var floors = new Dictionary<string, double>(StringComparer.Ordinal);
        if (options.MemoryMatchFloor is { } memory)
            floors[ItemKinds.MemoryEntry] = memory;
        if (options.KnowledgeMatchFloor is { } knowledge)
            floors[ItemKinds.KnowledgePassage] = knowledge;
        if (options.KnowledgeFileFloor is { } file)
            floors[ItemKinds.KnowledgeFile] = file;
        if (options.KnowledgePictureFloor is { } picture)
            floors[ItemKinds.KnowledgePicture] = picture;
        var gates = new Dictionary<string, double>(StringComparer.Ordinal);
        if (options.PastConversations.Gate is { } past)
            gates[ItemKinds.ConversationTurn] = past;
        return new EmbeddingOptions { KindFloors = floors, KindGates = gates };
    }

    private sealed class NoToolsOutsideATurn : IToolDispatcher
    {
        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolOutput.Failure($"The {call.Name} tool can only run inside a turn."));
    }
}
