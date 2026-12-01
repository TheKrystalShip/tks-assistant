using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Status;

namespace TheKrystalShip.Harness;

/// <summary>Builds the harness served over HTTP: the core, the daemons behind their sockets, plugin keys and the routes.</summary>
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

        services.AddHarnessCore(builder.Configuration);

        services.AddSingleton<PluginKeyStore>();
        services.AddSingleton<StatusReader>();
        services.AddHostedService<ImageSweep>();
        services.AddHostedService<BackendWatchWorker>();
        services.AddHostedService<Harness.Schedules.ScheduleClock>();

        configure?.Invoke(builder);

        var app = builder.Build();
        app.Use(PluginAuthentication.InvokeAsync);
        app.MapHarness();
        return app;
    }
}
