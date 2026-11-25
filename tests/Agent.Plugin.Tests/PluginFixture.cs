using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Plugin.Tests.Notes;
using TheKrystalShip.Harness;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

internal sealed class Window : ILlmContextWindow
{
    public int Current => 1_000_000;

    public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
}

/// <summary>A model that reads images at 1800 tokens each.</summary>
internal sealed class ReadsImages : ILlmImageInput
{
    public ImageInput Current { get; } = new(true, 1800);

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
}

/// <summary>Stands between the plugin and the harness; while closed, every request fails as a refused connection does.</summary>
internal sealed class Gate(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public volatile bool Open = true;

    /// <summary>While set, the pending-calls route alone fails as an unreachable harness does.</summary>
    public volatile bool FailPending;

    /// <summary>Every request the plugin made, as <c>METHOD /path</c>, whether or not it got through.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = new();

    /// <summary>Every request the harness answered, as <c>METHOD /path</c>, once its answer came back.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Answered { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var seen = $"{request.Method} {request.RequestUri!.AbsolutePath}";
        Seen.Enqueue(seen);
        if (FailPending && request.RequestUri.AbsolutePath.EndsWith("/pending", StringComparison.Ordinal))
            throw new HttpRequestException("connection refused");
        if (!Open)
            throw new HttpRequestException("connection refused");

        var response = await base.SendAsync(request, cancellationToken);
        Answered.Enqueue(seen);
        return response;
    }
}

/// <summary>A tool written in the test.</summary>
internal sealed class TestTool(string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run) : IPluginTool
{
    public string Name => name;

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context) => run(arguments, context);
}

/// <summary>
/// The example notes plugin and a real harness, each on a test server of its own, the plugin reaching
/// the harness through a handler that goes straight to the harness's server. The model is scripted.
/// </summary>
internal sealed class PluginFixture : IAsyncDisposable
{
    public const string PluginKey = "key-for-notes";

    private static readonly ProfileTool[] ExtraTools =
    [
        new() { Name = "explode", Description = "Always throws.", Class = ToolClasses.Read },
        new() { Name = "slow", Description = "Waits until the turn is cancelled.", Class = ToolClasses.Read },
        new() { Name = "import_notes", Description = "Reports progress.", Class = ToolClasses.Read },
        new() { Name = "guarded", Description = "Must never run unconfirmed.", Class = ToolClasses.Write, Replay = false },
    ];

    private readonly bool _extraTools;

    private readonly Action<WebApplication>? _pluginRoutes;

    private readonly WebApplication _harness;

    public PluginFixture(
        bool extraTools = false,
        Action<IServiceCollection>? services = null,
        IReadOnlyDictionary<string, string?>? harnessSettings = null,
        FakeSpeechBackend? speech = null,
        Action<WebApplication>? harnessRoutes = null,
        Action<WebApplication>? pluginRoutes = null,
        Action<IServiceCollection>? harnessServices = null)
    {
        _pluginRoutes = pluginRoutes;
        Speech = speech;
        Root = Path.Combine(Path.GetTempPath(), "plugin-" + Guid.NewGuid().ToString("N"));
        var prompts = Path.Combine(Root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.default.md"), "BASE");
        var keys = Path.Combine(Root, "plugin-keys");
        File.WriteAllText(keys, $"notes {PluginKey}\n");

        PluginDirectory = Path.Combine(Root, "plugin");
        CopyDirectory(Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin"), PluginDirectory);
        _extraTools = extraTools;

        var settings = new Dictionary<string, string?>
        {
            ["Harness:PluginKeysPath"] = keys,
            ["Harness:PromptsDirectory"] = prompts,
            ["Harness:BackendCheckInterval"] = "00:00:00",
            ["Harness:DisconnectGrace"] = "00:00:20",
            ["Harness:Heartbeat"] = "00:00:20",
            ["Conversation:DatabasePath"] = Path.Combine(Root, "state.db"),
            ["Llm:Model"] = "test-model",

            // Speech is off unless a test brings a daemon of its own: the real socket is never opened.
            ["Speech:Enabled"] = speech is null ? "false" : "true",
            ["Speech:SocketPath"] = Path.Combine(Root, "no-voice.sock"),
        };
        foreach (var (key, value) in harnessSettings ?? new Dictionary<string, string?>())
            settings[key] = value;

        _harness = HarnessHost.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.RemoveAll<IBackendScheduler>();
            builder.Services.AddSingleton<IBackendScheduler>(Scheduler);
            builder.Services.RemoveAll<ILlmContextWindow>();
            builder.Services.AddSingleton<ILlmContextWindow>(new Window());
            builder.Services.RemoveAll<ILlmImageInput>();
            builder.Services.AddSingleton<ILlmImageInput>(new ReadsImages());
            if (speech is not null)
            {
                builder.Services.RemoveAll<ISpeechBackend>();
                builder.Services.AddSingleton<ISpeechBackend>(speech);
            }

            harnessServices?.Invoke(builder.Services);
        });
        harnessRoutes?.Invoke(_harness);
        _harness.StartAsync().GetAwaiter().GetResult();
        Gate = new Gate(_harness.GetTestServer().CreateHandler());

        Plugin = BuildPlugin(services);
    }

    private readonly List<WebApplication> _restarted = [];

    /// <summary>A second plugin process of the same plugin on the same harness, as a restart leaves one.</summary>
    public async Task<WebApplication> RestartedPluginAsync(Action<IServiceCollection>? services)
    {
        var plugin = BuildPlugin(services);
        _restarted.Add(plugin);
        await plugin.StartAsync();
        return plugin;
    }

    /// <summary>A client of <paramref name="plugin"/>'s routes, signed in as <paramref name="subject"/>.</summary>
    public static HttpClient BrowserOf(WebApplication plugin, string subject = "u1", string name = "Una")
    {
        var client = plugin.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Person", $"{subject};{name}");
        client.DefaultRequestHeaders.Add("X-Role", "writer");
        return client;
    }

    private WebApplication BuildPlugin(Action<IServiceCollection>? services)
    {
        var app = NotesPlugin.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assistant:PluginId"] = "notes",
                ["Assistant:HarnessAddress"] = "http://harness.test",
                ["Assistant:PluginKey"] = PluginKey,
                ["Assistant:Directory"] = PluginDirectory,
                ["Assistant:DataDirectory"] = Path.Combine(Root, "data"),
            });
            builder.Services.AddHttpClient<HarnessClient>().ConfigurePrimaryHttpMessageHandler(() => Gate);
            builder.Services.Configure<AssistantPluginOptions>(options =>
            {
                options.RegistrationRetryInitial = TimeSpan.FromMilliseconds(20);
                options.RegistrationRetryMax = TimeSpan.FromMilliseconds(100);
                options.RegistrationWatchInterval = TimeSpan.FromMilliseconds(20);
                options.ReattachDelay = TimeSpan.FromMilliseconds(10);

                // Timers never fire inside a test; a test drives the sweeps it is about.
                options.Push.PollSeconds = 3600;
            });
            services?.Invoke(builder.Services);

            // The extra tools join the catalog the notes plugin declared in code.
            if (_extraTools)
            {
                var declarations = (ProfileDeclarations)builder.Services.Single(d => d.ServiceType == typeof(ProfileDeclarations)).ImplementationInstance!;
                declarations.Tools.AddRange(ExtraTools);
            }
        });
        _pluginRoutes?.Invoke(app);
        return app;
    }

    public string Root { get; }

    /// <summary>The speech daemon the harness was given; null when it has none.</summary>
    public FakeSpeechBackend? Speech { get; }

    public string PluginDirectory { get; }

    public FakeScheduler Scheduler { get; } = new();

    public Gate Gate { get; }

    public WebApplication Plugin { get; }

    public IServiceProvider PluginServices => Plugin.Services;

    public IServiceProvider HarnessServices => _harness.Services;

    public NoteBook Notes => Plugin.Services.GetRequiredService<NoteBook>();

    public PluginRegistration Registration => Plugin.Services.GetRequiredService<PluginRegistration>();

    public HarnessClient Harness => Plugin.Services.GetRequiredService<HarnessClient>();

    public async Task<PluginFixture> StartAsync()
    {
        await Plugin.StartAsync();
        return this;
    }

    /// <summary>Waits until the plugin's profile is registered at the harness.</summary>
    public Task WaitForRegistrationAsync() =>
        Eventually.Holds(() => Registration.Hash is not null, "the profile is registered");

    /// <summary>A client of the plugin's own routes, signed in as <paramref name="subject"/>; null signs in as nobody.</summary>
    public HttpClient Browser(string? subject = "u1", string name = "Una", string role = "writer")
    {
        var client = Plugin.GetTestClient();
        if (subject is not null)
        {
            client.DefaultRequestHeaders.Add("X-Person", $"{subject};{name}");
            client.DefaultRequestHeaders.Add("X-Role", role);
        }

        return client;
    }

    /// <summary>A client of the harness itself, holding the plugin's key.</summary>
    public HttpClient HarnessClientDirect()
    {
        var client = _harness.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PluginKey);
        return client;
    }

    public Task<BrowserSse> TurnAsync(
        HttpClient browser, string? prompt, string conversation = "c1", string? messageId = null, object? answers = null,
        IReadOnlyList<string>? attachments = null, string? timeZone = null, string? profileHash = null,
        IReadOnlyDictionary<string, object?>? more = null)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["prompt"] = prompt,
            ["answers"] = answers,
            ["attachments"] = attachments,
            ["conversationId"] = conversation,
            ["messageId"] = messageId,
            ["profileHash"] = profileHash,
        }.Concat(more ?? new Dictionary<string, object?>()).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value));
        var request = new HttpRequestMessage(HttpMethod.Post, "/assistant/turn")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (timeZone is not null)
            request.Headers.Add("X-Time-Zone", timeZone);
        return BrowserSse.OpenAsync(browser, request);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var restarted in _restarted)
        {
            await restarted.StopAsync();
            await restarted.DisposeAsync();
        }

        await Plugin.StopAsync();
        await Plugin.DisposeAsync();
        await _harness.StopAsync();
        await _harness.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}

/// <summary>One frame of a plugin's stream to a browser.</summary>
internal sealed record BrowserFrame(string Event, long? Id, JsonElement Data)
{
    /// <summary>A string field; <paramref name="name"/> may be a dotted path into nested objects.</summary>
    public string? Str(string name)
    {
        var at = Data;
        foreach (var part in name.Split('.'))
        {
            if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty(part, out at))
                return null;
        }

        return at.ValueKind == JsonValueKind.String ? at.GetString() : null;
    }

    public bool Has(string name) => Data.TryGetProperty(name, out _);
}

/// <summary>An open stream from the plugin, read a frame at a time.</summary>
internal sealed class BrowserSse : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;
    private readonly CancellationTokenSource _abort;

    private BrowserSse(HttpResponseMessage response, StreamReader reader, CancellationTokenSource abort)
    {
        _response = response;
        _reader = reader;
        _abort = abort;
    }

    public System.Net.HttpStatusCode Status => _response.StatusCode;

    public HttpResponseMessage Response => _response;

    public static async Task<BrowserSse> OpenAsync(HttpClient client, HttpRequestMessage request)
    {
        var abort = new CancellationTokenSource();
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, abort.Token);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
        return new BrowserSse(response, reader, abort);
    }

    /// <summary>The next frame; null when the stream ended. Comment lines are skipped.</summary>
    public async Task<BrowserFrame?> NextAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string? name = null;
        long? id = null;
        string? data = null;
        while (true)
        {
            var line = await _reader.ReadLineAsync(timeout.Token);
            if (line is null)
                return null;
            if (line.Length == 0)
            {
                if (name is null)
                    continue;
                return new BrowserFrame(name, id, JsonDocument.Parse(data ?? "{}").RootElement.Clone());
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("id: ", StringComparison.Ordinal)) id = long.Parse(line[4..]);
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
    }

    public async Task<List<BrowserFrame>> ReadToEndAsync()
    {
        var frames = new List<BrowserFrame>();
        while (await NextAsync() is { } frame)
            frames.Add(frame);
        return frames;
    }

    /// <summary>Reads frames until one named <paramref name="name"/>; the frames before it come back with it.</summary>
    public async Task<(BrowserFrame Found, List<BrowserFrame> Before)> UntilAsync(string name)
    {
        var before = new List<BrowserFrame>();
        while (await NextAsync() is { } frame)
        {
            if (frame.Event == name)
                return (frame, before);
            before.Add(frame);
        }

        throw new InvalidOperationException($"The stream ended without a {name} frame; saw: {string.Join(", ", before.Select(f => f.Event))}");
    }

    public async ValueTask DisposeAsync()
    {
        await _abort.CancelAsync();
        _reader.Dispose();
        _response.Dispose();
        _abort.Dispose();
    }
}
