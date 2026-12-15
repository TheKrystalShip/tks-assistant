using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Embedding.LlamaCpp;
using TheKrystalShip.Gpu;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Models;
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
/// Builds the harness served over HTTP: the core, the daemons behind their sockets, the front's keys, the agents it reaches
/// over MCP as the people it holds grants for, and the routes.
/// </summary>
public static class HarnessHost
{
    /// <summary>Refuses a listen address that is not on this machine alone: every address must be a loopback one.</summary>
    /// <exception cref="InvalidOperationException">An address is not loopback.</exception>
    internal static void RequireLoopback(string urls)
    {
        foreach (var url in urls.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Kestrel's wildcard forms (+, *, 0.0.0.0, [::]) do not parse as a host here, and are all non-loopback.
            var host = Uri.TryCreate(url.Replace("://+", "://wildcard", StringComparison.Ordinal).Replace("://*", "://wildcard", StringComparison.Ordinal), UriKind.Absolute, out var uri)
                ? uri.Host
                : url;
            var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));
            if (!loopback)
                throw new InvalidOperationException(
                    $"Harness:Listen '{url}' is not a loopback address. The harness is reached by the front on this machine only; "
                    + "listen on http://127.0.0.1:<port>.");
        }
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

        // The listen address is the harness's own setting unless the host was given one outright. Only the front, on this
        // machine, reaches the harness: an address beyond loopback is refused.
        var listen = builder.Configuration[WebHostDefaults.ServerUrlsKey] is { Length: > 0 } given
            ? given
            : builder.Configuration[$"{HarnessOptions.Section}:{nameof(HarnessOptions.Listen)}"] ?? new HarnessOptions().Listen;
        RequireLoopback(listen);
        builder.WebHost.UseUrls(listen);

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
        services.AddSingleton<ICardShare, BrokerCardShare>();

        services.AddHarnessCore(builder.Configuration);

        services.AddSingleton<FrontKeyStore>();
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
        services.AddHostedService<ImageSweep>();
        services.AddHostedService<Voice.VoiceSweep>();
        services.AddHostedService<BackendWatchWorker>();
        services.AddHostedService<Harness.Schedules.ScheduleClock>();
        services.AddHostedService<Harness.Notices.NoticeClock>();

        configure?.Invoke(builder);

        var app = builder.Build();
        app.Use(FrontAuthentication.InvokeAsync);
        app.MapHarness();
        return app;
    }
}

/// <summary>The services of the assistant service: the grants, the agents' definitions and the MCP client that runs their tools.</summary>
internal static class AssistantServices
{
    public static IServiceCollection AddAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AssistantOptions>(configuration.GetSection(AssistantOptions.Section));

        services.AddSingleton(provider =>
            new AuthClient(new HttpClient(), provider.GetRequiredService<IOptions<AssistantOptions>>()));
        services.AddSingleton(_ => new AgentHttp(new HttpClient()));
        services.AddSingleton<AgentLinks>();
        services.AddSingleton(provider =>
        {
            var configured = provider.GetRequiredService<IOptions<AssistantOptions>>().Value.GrantsPath;
            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = Path.Combine(provider.GetRequiredService<HarnessState>().Directory, "assistant-grants.db");
            }

            return new GrantStore(configured);
        });
        services.AddSingleton<GrantBook>();
        services.AddSingleton<EntitlementBook>();
        services.AddSingleton<StandingBook>();
        services.AddSingleton<IAgentGrants>(provider => provider.GetRequiredService<StandingBook>());
        services.AddSingleton<AgentDefinitions>();
        services.AddSingleton<McpAgentTools>();
        services.AddSingleton<IAgentTools>(provider => provider.GetRequiredService<McpAgentTools>());
        services.AddSingleton<McpAgentEvents>();
        services.AddSingleton<Events.IAgentEvents>(provider => provider.GetRequiredService<McpAgentEvents>());
        services.AddSingleton<EventDriver>();
        services.AddHostedService(provider => provider.GetRequiredService<EventDriver>());
        services.AddSingleton(provider => new MonitorDriver(
            provider.GetRequiredService<Monitors.MonitorBook>(),
            provider.GetRequiredService<IAgentTools>(),
            provider.GetRequiredService<GrantBook>(),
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
