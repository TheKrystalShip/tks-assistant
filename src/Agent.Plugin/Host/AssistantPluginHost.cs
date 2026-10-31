using System.Reflection;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The host of a plugin, which is the same for every plugin: a settings file beside the binary as the
/// configuration floor, journald logging, the <c>Assistant</c> section's options, the plugin package and
/// its routes. A plugin's <c>Program.cs</c> holds its domain and nothing else.
/// </summary>
/// <example>
/// <code>
/// var builder = AssistantPlugin.CreateBuilder(args, pluginId: "moviebot");
/// builder.Services.AddHttpClient&lt;CinemaApi&gt;(...);
/// builder.Plugin.AddGeneratedTools().AddPeople&lt;CinemaPeople&gt;().AddTurnContext&lt;CinemaTurnContext&gt;();
/// var app = builder.Build();
/// app.MapAssistantPlugin();
/// app.Run();
/// </code>
/// </example>
public static class AssistantPlugin
{
    /// <summary>The address of a harness on the machine of the plugin.</summary>
    public const string DefaultHarnessAddress = "http://127.0.0.1:8082";

    /// <summary>Where the harness is asked whether it holds the plugin's profile: alive, and registered or not.</summary>
    public const string HealthPath = "/health";

    /// <summary>
    /// Starts a plugin's host. The settings file <c>&lt;pluginId&gt;-assistant.settings.json</c> (and its
    /// environment variant) is read from beside the binary when it exists, or from <paramref name="settingsFile"/>,
    /// which must exist. It is the floor: the environment, an env file and the command line still override
    /// one key of it. The <c>Assistant</c> section configures the plugin package
    /// (<see cref="AssistantPluginOptions"/>); its <c>Listen</c> key is the address the host serves.
    /// </summary>
    /// <param name="args">The command line.</param>
    /// <param name="pluginId">The plugin's id at the harness.</param>
    /// <param name="settingsFile">The settings file's name beside the binary, when it is not the default.</param>
    public static AssistantPluginApplicationBuilder CreateBuilder(string[] args, string pluginId, string? settingsFile = null)
    {
        var host = WebApplication.CreateBuilder(args);

        // The file ships beside the binary and is loaded by absolute path: under systemd the working
        // directory is not reliably the content root, and a relative path would start the plugin with none
        // of its configuration. It goes at the front of the source list, so everything above it overrides.
        var environment = host.Environment.EnvironmentName;
        var file = settingsFile ?? $"{pluginId}-assistant.settings.json";
        var variant = Path.ChangeExtension(file, null) + $".{environment}.json";
        foreach (var (name, optional) in new[] { (variant, true), (file, settingsFile is null) })
        {
            host.Configuration.Sources.Insert(0, new JsonConfigurationSource
            {
                FileProvider = new PhysicalFileProvider(AppContext.BaseDirectory),
                Path = name,
                Optional = optional,
                ReloadOnChange = false,
            });
        }

        // The framework's harness watch polls the harness every few seconds, and an HttpClient logs two
        // Information lines per request. This default sits below every other source, so a settings file,
        // the environment or the command line sets the category's level outright.
        host.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { [$"Logging:LogLevel:{HttpClientLogCategory}"] = nameof(LogLevel.Warning) },
        });

        // One journald-native sink: the <N> syslog priority prefix lets `journalctl -p` filter by level.
        host.Logging.ClearProviders();
        host.Logging.AddSystemdConsole();

        var plugin = host.Services.AddAssistantPlugin(host.Configuration);
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
        host.Services.Configure<AssistantPluginOptions>(options =>
        {
            options.PluginId = pluginId;
            if (options.Version.Length == 0)
                options.Version = version;
            options.HarnessAddress ??= new Uri(DefaultHarnessAddress);
            if (options.Directory.Length == 0)
                options.Directory = Path.Combine(AppContext.BaseDirectory, PluginProfileLoader.DefaultDirectory);
        });

        return new AssistantPluginApplicationBuilder(host, plugin);
    }

    /// <summary>The category prefix of every typed and named <c>HttpClient</c>'s request log.</summary>
    internal const string HttpClientLogCategory = "System.Net.Http.HttpClient";

    internal const string AssistantPluginOptionsSection =PluginServiceCollectionExtensions.DefaultSection;

    /// <summary>
    /// Maps the plugin's relayed routes (<see cref="PluginServiceCollectionExtensions.MapAssistant"/>)
    /// and <c>/health</c>: alive, whether the
    /// harness holds the plugin's profile and under which hash. A plugin that puts its own middleware in
    /// front (sign-in, CORS) adds it before this call. The relayed routes' group is returned for the plugin's
    /// own conventions.
    /// </summary>
    public static RouteGroupBuilder MapAssistantPlugin(this WebApplication app, string prefix = "")
    {
        var options = app.Services.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
        if (options.PluginKey.Length == 0)
            app.Logger.LogError("Assistant:PluginKey is not set: the harness will refuse this plugin and the assistant is unavailable.");

        var routes = app.MapAssistant(prefix);

        // A plugin the harness has not accepted is running and of no use, so a deploy waits for registered.
        app.MapGet(HealthPath, (RequestDelegate)(http =>
        {
            var registration = http.RequestServices.GetRequiredService<PluginRegistration>();
            return http.Response.WriteAsJsonAsync(
                new HealthBody("ok", registration.Hash is not null, registration.Hash), PluginHostJson.Default.HealthBody);
        }));
        return routes;
    }
}

/// <summary>A plugin's host being built. It is a <see cref="WebApplicationBuilder"/> with the plugin package already added.</summary>
public sealed class AssistantPluginApplicationBuilder
{
    private readonly WebApplicationBuilder _host;

    internal AssistantPluginApplicationBuilder(WebApplicationBuilder host, IAssistantPluginBuilder plugin)
    {
        _host = host;
        Plugin = plugin;
    }

    /// <summary>The plugin's own registrations: its tools, sign-in, turn context, guards and speech.</summary>
    public IAssistantPluginBuilder Plugin { get; }

    /// <summary>The service collection of the host.</summary>
    public IServiceCollection Services => _host.Services;

    /// <summary>The host's configuration.</summary>
    public ConfigurationManager Configuration => _host.Configuration;

    /// <summary>The host's environment.</summary>
    public IWebHostEnvironment Environment => _host.Environment;

    /// <summary>The host's logging.</summary>
    public ILoggingBuilder Logging => _host.Logging;

    /// <summary>The web host, for what the plugin configures that this builder does not wrap.</summary>
    public WebApplicationBuilder Host => _host;

    /// <summary>
    /// Builds the application. <c>Assistant:Listen</c> is read here, after every configuration source the
    /// plugin added to <see cref="Configuration"/>, and becomes the address the host serves.
    /// </summary>
    public WebApplication Build()
    {
        if (_host.Configuration[$"{AssistantPlugin.AssistantPluginOptionsSection}:Listen"] is { Length: > 0 } listen)
            _host.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = listen });

        return _host.Build();
    }

    /// <summary>
    /// Declares a plugin that keeps no state and tells nobody anything: a proposal waits in memory for the
    /// person in the chat that made it, and no notification history, subscription or key is kept. Whatever
    /// the configuration says, <see cref="AssistantPluginOptions.DataDirectory"/> is blank and
    /// <see cref="PluginPushOptions.Enabled"/> is false, so no notification route stores or pushes anything.
    /// </summary>
    public AssistantPluginApplicationBuilder KeepsNoState()
    {
        _host.Services.PostConfigure<AssistantPluginOptions>(options =>
        {
            options.DataDirectory = "";
            options.Push.Enabled = false;
        });
        return this;
    }
}

internal sealed record HealthBody(string Status, bool Registered, string? Profile);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HealthBody))]
internal sealed partial class PluginHostJson : JsonSerializerContext;
