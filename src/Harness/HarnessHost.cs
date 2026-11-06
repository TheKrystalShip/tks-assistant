using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;
using TheKrystalShip.Harness.Prompts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness;

/// <summary>Builds the harness: its services, the model stack under them, and its routes.</summary>
public static class HarnessHost
{
    /// <summary>
    /// The harness, ready to run. <paramref name="configure"/> runs after the harness has registered
    /// its services, so a test replaces a backend by registering its own.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSystemdConsole();

        // The listen address is the harness's own setting unless the host was given one outright.
        if (string.IsNullOrEmpty(builder.Configuration[WebHostDefaults.ServerUrlsKey]))
            builder.WebHost.UseUrls(
                builder.Configuration[$"{HarnessOptions.Section}:{nameof(HarnessOptions.Listen)}"]
                ?? new HarnessOptions().Listen);

        // A profile can carry skills with bodies, so the bound is generous. An attachment's upload raises it
        // for its own request to the largest file it takes.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 8 * 1024 * 1024);

        var services = builder.Services;
        services.Configure<HarnessOptions>(builder.Configuration.GetSection(HarnessOptions.Section));
        services.Configure<SpeechOptions>(builder.Configuration.GetSection(SpeechOptions.Section));
        services.AddSingleton<ISpeechBackend>(provider =>
        {
            var speech = provider.GetRequiredService<IOptions<SpeechOptions>>().Value;
            return speech.Enabled && !string.IsNullOrWhiteSpace(speech.SocketPath)
                ? new DaemonSpeechBackend(speech.SocketPath, provider.GetRequiredService<ILogger<DaemonSpeechBackend>>())
                : new NoSpeechBackend();
        });
        services.AddSingleton<SpeechService>();

        services.Configure<ImageOptions>(builder.Configuration.GetSection(ImageOptions.Section));
        services.AddSingleton<IImageBackend>(provider =>
        {
            var images = provider.GetRequiredService<IOptions<ImageOptions>>().Value;
            return images.Enabled && !string.IsNullOrWhiteSpace(images.SocketPath)
                ? new DaemonImageBackend(images.SocketPath, provider.GetRequiredService<ILoggerFactory>())
                : new NoImageBackend();
        });
        services.AddSingleton<ImageService>();
        services.AddHostedService<ImageSweep>();

        // The model stack: the scheduler, the conversation and memory stores, the loop. The loop wants a
        // dispatcher registered; every turn brings its own, so this one only refuses.
        services.AddLocalLlm(builder.Configuration);
        services.AddSingleton<IToolDispatcher, NoToolsOutsideATurn>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PluginKeyStore>();
        services.AddSingleton<BaseToolCatalog>();
        services.AddSingleton<PromptComposer>();
        services.AddSingleton<ProfileRegistry>();
        services.AddSingleton<ProfileWarmer>();
        services.AddSingleton<PageFetcher>();
        services.Configure<WebSearchOptions>(builder.Configuration.GetSection(WebSearchOptions.Section));
        services.AddSingleton<WebSearchBudget>();
        services.AddSingleton<WebSearchClient>();
        services.AddSingleton<UsageLedger>();
        services.AddSingleton<StatusReader>();
        services.AddSingleton<IReminderSource, MemoryIndexSource>();
        services.AddSingleton<TurnReminder>();
        services.AddSingleton<PersonEvents>();
        services.AddSingleton<TurnManager>();
        services.AddHostedService<BackendWatchWorker>();

        configure?.Invoke(builder);

        var app = builder.Build();
        app.Use(PluginAuthentication.InvokeAsync);
        app.MapHarness();
        return app;
    }

    private sealed class NoToolsOutsideATurn : IToolDispatcher
    {
        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(ToolOutput.Failure($"The {call.Name} tool can only run inside a turn."));
    }
}
