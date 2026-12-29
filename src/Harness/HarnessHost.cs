using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Hosting;
using TheKrystalShip.Embedding.LlamaCpp;
using TheKrystalShip.Gpu;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Outside;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;

using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness;

/// <summary>
/// Builds the harness served over HTTP: the core, the daemons behind their sockets, the agents it reaches over MCP with the
/// headers each agent's configuration gives, and the routes.
/// </summary>
public static class HarnessHost
{
    /// <summary>
    /// The account's own directory for the harness's state: <c>%LOCALAPPDATA%\tks-assistant</c> on Windows, and
    /// <c>$XDG_STATE_HOME/tks-assistant</c> elsewhere, which is <c>~/.local/state/tks-assistant</c> when it is unset.
    /// </summary>
    internal static string UserStateDirectory()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tks-assistant");

        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } given && Path.IsPathRooted(given)
            ? given
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(state, "tks-assistant");
    }

    /// <summary>
    /// The harness, ready to run. <paramref name="configure"/> runs after the harness has registered
    /// its services, so a test replaces a backend by registering its own.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSystemdConsole();

        // What the harness keeps lives in the state directory of the account it runs as, unless the host names a file: every
        // other source of configuration comes before this one.
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["Conversation:DatabasePath"] = Path.Combine(UserStateDirectory(), "assistant.db"),
            },
        });

        // The listen address is the harness's own setting unless the host was given one outright. Only programs on this
        // machine reach the harness: an address beyond loopback is refused. On a unix socket, the socket's directory decides
        // which accounts reach it.
        var listen = builder.Configuration[WebHostDefaults.ServerUrlsKey] is { Length: > 0 } given
            ? given
            : builder.Configuration[$"{HarnessOptions.Section}:{nameof(HarnessOptions.Listen)}"] ?? new HarnessOptions().Listen;
        LocalAddress.RequireLoopback(listen, "Harness:Listen");
        LocalAddress.ClaimSocket(listen);
        builder.WebHost.UseUrls(LocalAddress.ListenUrl(listen));

        // A profile can carry skills with bodies, so the bound is generous. An attachment's upload raises it
        // for its own request to the largest file it takes.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 8 * 1024 * 1024);

        var services = builder.Services;

        // The daemons behind their sockets, when the host is configured with them; the core answers
        // with an absence otherwise.
        services.AddSingleton<ISpeechBackend>(provider =>
        {
            var speech = provider.GetRequiredService<IOptions<SpeechOptions>>().Value;
            return speech.Enabled && !string.IsNullOrWhiteSpace(speech.SocketPath)
                ? new DaemonSpeechBackend(speech.SocketPath, provider.GetRequiredService<ILogger<DaemonSpeechBackend>>())
                : new NoSpeechBackend();
        });
        services.AddSingleton<IImageBackend>(provider =>
        {
            var images = provider.GetRequiredService<IOptions<ImageOptions>>().Value;
            return images.Enabled && !string.IsNullOrWhiteSpace(images.SocketPath)
                ? new DaemonImageBackend(images.SocketPath, provider.GetRequiredService<ILoggerFactory>())
                : new NoImageBackend();
        });

        // The card the models share, as its broker divides it: whether a drawing job fits, and the Models panel's figures.
        services.Configure<CardOptions>(builder.Configuration.GetSection(CardOptions.Section));
        services.AddSingleton<ICardShare>(provider =>
            provider.GetRequiredService<IOptions<CardOptions>>() is { Value.SocketPath.Length: > 0 } card
                ? new BrokerCardShare(card, provider.GetRequiredService<TimeProvider>())
                : new NoCardShare());

        // The language model lends the card while nobody uses the assistant, on a host that names the unit to stop. The first
        // hosted service, so the others find out at their start whether the model is there.
        var lending = builder.Configuration.GetSection(ModelLendingOptions.Section).Get<ModelLendingOptions>() ?? new ModelLendingOptions();
        if (!string.IsNullOrWhiteSpace(lending.Unit))
        {
            if (lending.Problem is { } problem)
                throw new InvalidOperationException(problem + ".");
            services.AddSingleton<LlamaCppSlots>();
            services.AddSingleton<IGpuLender>(provider => new GpuLender(
                new GpuClientOptions { SocketPath = lending.SocketPath, Tenant = lending.Tenant }, provider.GetRequiredService<ILogger<GpuLender>>()));
            services.AddSingleton<IModelUnit>(provider => new SystemdUnit(lending.Unit, provider.GetRequiredService<ILogger<SystemdUnit>>()));
            services.AddSingleton(provider => new ModelLending(
                lending, provider.GetRequiredService<IGpuLender>(), provider.GetRequiredService<IModelUnit>(),
                provider.GetRequiredService<LlamaCppSlots>().BusyAsync, provider.GetRequiredService<Voice.VoiceSessions>(),
                provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<ModelLending>>()));
            services.AddSingleton<IBackendPresence>(provider => provider.GetRequiredService<ModelLending>());
            services.AddHostedService(provider => provider.GetRequiredService<ModelLending>());
        }

        services.AddHarnessCore(builder.Configuration);

        // Another company's agent answers in place of the language model, on a host that names one.
        services.AddOutsideAgent(builder.Configuration);

        services.AddAssistant(builder.Configuration);
        services.AddSingleton<StatusReader>();
        // The embedding model is the host's router (Llm:Embedding), holding the card through its broker when the host
        // gives it a budget (Llm:Embedding:Gpu), and the memory's entries are embedded in the background. A host with a
        // query router (Llm:Embedding:Query) embeds the searches' queries there, on the processor, so a search neither
        // waits for the card nor takes it from speech.
        var router = builder.Configuration.GetSection(EmbeddingSections.Router).Get<LlamaRouterOptions>() ?? new LlamaRouterOptions();
        if (router.IsConfigured)
        {
            var gpu = builder.Configuration.GetSection(EmbeddingSections.Gpu).Get<EmbeddingGpuOptions>() ?? new EmbeddingGpuOptions();
            var query = builder.Configuration.GetSection(EmbeddingSections.Query).Get<LlamaRouterOptions>() ?? new LlamaRouterOptions();
            query.Model ??= router.Model;
            query.ApiKey ??= router.ApiKey;
            services.AddSingleton(provider => new LlamaRouterEmbedder(router, provider.GetRequiredService<ILogger<LlamaRouterEmbedder>>()));
            services.Replace(ServiceDescriptor.Singleton<ITextEmbedder>(provider =>
            {
                var embedder = provider.GetRequiredService<LlamaRouterEmbedder>();
                ITextEmbedder documents = gpu.BudgetMiB <= 0
                    ? embedder
                    : new GpuLeasedEmbedder(
                        embedder, embedder.UnloadAsync,
                        new GpuClient(new GpuClientOptions { SocketPath = gpu.SocketPath, Tenant = gpu.Tenant }, provider.GetRequiredService<ILogger<GpuClient>>()),
                        gpu, provider.GetRequiredService<ILogger<GpuLeasedEmbedder>>());
                return query.IsConfigured
                    ? new QueryRoutedEmbedder(documents, new LlamaRouterEmbedder(query, provider.GetRequiredService<ILogger<LlamaRouterEmbedder>>()))
                    : documents;
            }));
        }

        services.AddHostedService<MemoryEmbeddingSweep>();
        services.AddHostedService<KnowledgeSweep>();
        services.AddSingleton<MemoryReadingSweep>();
        services.AddHostedService(provider => provider.GetRequiredService<MemoryReadingSweep>());
        services.AddSingleton<PastSweep>();
        services.AddHostedService(provider => provider.GetRequiredService<PastSweep>());
        services.AddHostedService<ImageSweep>();
        services.AddHostedService<Voice.VoiceSweep>();
        services.AddHostedService<BackendWatchWorker>();
        services.AddHostedService<Harness.Notices.NoticeClock>();

        configure?.Invoke(builder);

        var app = builder.Build();
        app.Use(LocalOnly.InvokeAsync);
        app.Use(AgentScope.InvokeAsync);
        app.UseWebSockets();
        app.MapHarness();
        return app;
    }
}

/// <summary>The services of the assistant service: the agents' headers, their definitions and the MCP client that runs their tools.</summary>
internal static class AssistantServices
{
    public static IServiceCollection AddAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AssistantOptions>(configuration.GetSection(AssistantOptions.Section));
        services.AddSingleton<IValidateOptions<AssistantOptions>, AgentsValidation>();
        services.AddOptions<AssistantOptions>().ValidateOnStart();
        services.AddSingleton<Holdings.IHoldingRules, AgentHoldingRules>();

        services.AddSingleton(_ => new HeaderSourceHttp());
        services.AddSingleton<AgentHeaders>();
        services.AddSingleton<Shell.IHarnessKeys, AgentKeys>();
        services.AddSingleton<IAgentAccess>(provider => provider.GetRequiredService<AgentHeaders>());
        services.AddSingleton(_ => new AgentHttp(new HttpClient()));
        services.AddSingleton<AgentLinks>();
        services.AddSingleton<AgentDefinitions>();
        services.AddSingleton<McpAgentTools>();
        services.AddSingleton<IAgentTools>(provider => provider.GetRequiredService<McpAgentTools>());
        services.AddSingleton<McpAgentEvents>();
        services.AddSingleton<Events.IAgentEvents>(provider => provider.GetRequiredService<McpAgentEvents>());
        services.AddSingleton(provider => new MonitorDriver(
            provider.GetRequiredService<Monitors.MonitorBook>(),
            provider.GetRequiredService<IAgentTools>(),
            provider.GetRequiredService<AgentLinks>(),
            provider.GetRequiredService<AgentHeaders>(),
            provider.GetRequiredService<IOptions<AssistantOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<MonitorDriver>>()));
        services.AddHostedService(provider => provider.GetRequiredService<MonitorDriver>());
        services.AddSingleton<WorkDriver>();
        services.AddHostedService(provider => provider.GetRequiredService<WorkDriver>());
        services.AddHostedService<DefinitionReader>();
        return services;
    }
}

/// <summary>Refuses to start on an agent whose configuration says two ways of reaching it, or gives what its way does not take.</summary>
internal sealed class AgentsValidation : IValidateOptions<AssistantOptions>
{
    public ValidateOptionsResult Validate(string? name, AssistantOptions options)
    {
        var problems = options.Agents
            .Where(a => a.Value.Problem is not null)
            .Select(a => $"Assistant:Agents:{a.Key} {a.Value.Problem}.")
            .ToList();
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
