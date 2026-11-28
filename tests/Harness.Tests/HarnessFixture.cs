using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A window that never changes.</summary>
internal sealed class FixedWindow(int tokens) : ILlmContextWindow
{
    public int Current => tokens;

    public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(tokens);
}

/// <summary>A topology the test sets: it has read nothing until <see cref="ReadAt"/> is given.</summary>
internal sealed class FakeTopology : IBackendTopology
{
    public int Slots { get; set; }

    public long Epoch => 0;

    public DateTimeOffset? LastRestartSeen => null;

    public DateTimeOffset? ReadAt { get; set; }

    public DateTimeOffset? LastReadAt => ReadAt;

    public Task RefreshAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void ReportUnreachable()
    {
    }
}

/// <summary>The model server's answer about images, as the test sets it: images read at 1800 tokens unless told otherwise.</summary>
internal sealed class FakeImages : ILlmImageInput
{
    public ImageInput Input { get; set; } = new(true, 1800);

    public ImageInput Current => Input;

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Input);
}

/// <summary>A clock that stands still, in UTC wherever the tests run.</summary>
internal sealed class FixedClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 10, 9, 14, 3, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>
/// The harness over a scripted model, on a test server, with a key file, a prompts directory and a
/// database of its own.
/// </summary>
internal sealed class HarnessFixture : IAsyncDisposable
{
    public const string KgsmKey = "key-for-kgsm";
    public const string MoviesKey = "key-for-movies";

    private readonly WebApplication _app;

    public HarnessFixture(
        IReadOnlyDictionary<string, string?>? settings = null,
        string model = "test-model",
        Action<WebApplicationBuilder>? configure = null,
        FakeSpeechBackend? speech = null)
    {
        Speech = speech;
        Root = Path.Combine(Path.GetTempPath(), "harness-" + Guid.NewGuid().ToString("N"));
        PromptsDirectory = Path.Combine(Root, "prompts");
        KeysPath = Path.Combine(Root, "plugin-keys");
        Directory.CreateDirectory(PromptsDirectory);
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.default.md"), "BASE-DEFAULT");
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.gemma.md"), "BASE-GEMMA");
        File.WriteAllText(KeysPath, $"# plugins\n\nkgsm {KgsmKey}\nmovies {MoviesKey}\n");

        var configuration = new Dictionary<string, string?>
        {
            ["Harness:PluginKeysPath"] = KeysPath,
            ["Harness:PromptsDirectory"] = PromptsDirectory,
            ["Harness:BackendCheckInterval"] = "00:00:00",
            ["Harness:Heartbeat"] = "00:00:20",
            ["Conversation:DatabasePath"] = Path.Combine(Root, "state.db"),
            ["Llm:Model"] = model,

            // Speech is off unless a test brings a daemon of its own: the real socket is never opened.
            ["Speech:Enabled"] = speech is null ? "false" : "true",
            ["Speech:SocketPath"] = Path.Combine(Root, "no-voice.sock"),
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            configuration[key] = value;

        _app = HarnessHost.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(configuration);

            builder.Services.RemoveAll<IBackendScheduler>();
            builder.Services.AddSingleton<IBackendScheduler>(Scheduler);
            builder.Services.RemoveAll<IBackendTopology>();
            builder.Services.AddSingleton<IBackendTopology>(Topology);
            builder.Services.RemoveAll<ILlmContextWindow>();
            builder.Services.AddSingleton<ILlmContextWindow>(new FixedWindow(1_000_000));
            builder.Services.RemoveAll<ILlmImageInput>();
            builder.Services.AddSingleton<ILlmImageInput>(Images);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new FixedClock());
            if (speech is not null)
            {
                builder.Services.RemoveAll<ISpeechBackend>();
                builder.Services.AddSingleton<ISpeechBackend>(speech);
            }

            configure?.Invoke(builder);
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public string Root { get; }

    /// <summary>The speech daemon the harness was given; null when it has none.</summary>
    public FakeSpeechBackend? Speech { get; }

    public string PromptsDirectory { get; }

    public string KeysPath { get; }

    public FakeScheduler Scheduler { get; } = new();

    public FakeTopology Topology { get; } = new();

    public FakeImages Images { get; } = new();

    public IServiceProvider Services => _app.Services;

    /// <summary>A client for the plugin holding <paramref name="key"/>; null sends no key.</summary>
    public HttpClient Client(string? key = KgsmKey)
    {
        var client = _app.GetTestClient();
        if (key is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>Registers <paramref name="profile"/> and returns its hash.</summary>
    public async Task<string> RegisterAsync(PluginProfile profile, string? key = KgsmKey)
    {
        using var client = Client(key);
        var response = await client.PutAsync(
            HarnessRoutes.Profile(profile.Id),
            JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));
        response.EnsureSuccessStatusCode();
        var registered = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ProfileRegistered);
        return registered!.Hash;
    }

    /// <summary>Opens a turn and returns its stream.</summary>
    public Task<SseStream> OpenTurnAsync(
        string hash,
        string messageId = "m1",
        string prompt = "hello",
        string conversation = "c1",
        string? key = KgsmKey,
        Action<TurnRequest>? shape = null,
        bool asPlugin = false)
    {
        var request = new TurnRequest
        {
            MessageId = messageId,
            ProfileHash = hash,
            ConversationId = conversation,
            Person = new TurnPerson { Subject = "user-1", DisplayName = "Una" },
            Prompt = prompt,
        };
        shape?.Invoke(request);
        return SseStream.OpenAsync(
            Client(key),
            new HttpRequestMessage(HttpMethod.Post, asPlugin ? HarnessRoutes.TurnsForPlugin : HarnessRoutes.Turns)
            {
                Content = JsonContent.Create(request, AgentContractsJsonContext.Default.TurnRequest),
            });
    }

    public Task<SseStream> ReattachAsync(string turnId, long after = 0, string? key = KgsmKey) =>
        SseStream.OpenAsync(Client(key), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.Events(turnId, after)));

    public async Task<HttpResponseMessage> PostResultAsync(
        string turnId, string callId, ToolResultPost post, string? key = KgsmKey)
    {
        using var client = Client(key);
        return await client.PostAsync(
            HarnessRoutes.ToolResult(turnId, callId),
            JsonContent.Create(post, AgentContractsJsonContext.Default.ToolResultPost));
    }

    public async Task<HttpResponseMessage> PostProgressAsync(string turnId, string callId, string text, string? key = KgsmKey)
    {
        using var client = Client(key);
        return await client.PostAsync(
            HarnessRoutes.ToolProgress(turnId, callId),
            JsonContent.Create(new ToolProgressPost { Text = text }, AgentContractsJsonContext.Default.ToolProgressPost));
    }

    public async Task<PendingToolCalls> PendingAsync(string turnId, string? key = KgsmKey)
    {
        using var client = Client(key);
        return (await client.GetFromJsonAsync(HarnessRoutes.Pending(turnId), AgentContractsJsonContext.Default.PendingToolCalls))!;
    }

    /// <summary>
    /// Stops a running turn as a harness shutting down stops it, the one way a turn is given up without its person
    /// stopping it: a turn that wrote steps stays unfinished.
    /// </summary>
    public void Abandon(string turnId, string plugin = "kgsm") =>
        Services.GetRequiredService<TheKrystalShip.Harness.LocalHarness>().Find(plugin, turnId)!.CancelAbandoned();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Profiles the tests register.</summary>
internal static class Profiles
{
    public static JsonElement Schema() =>
        JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""").RootElement.Clone();

    public static ProfileTool Tool(string name, string toolClass = ToolClasses.Read, int? timeoutSeconds = null) => new()
    {
        Name = name,
        Description = $"The {name} tool.",
        Parameters = Schema(),
        Class = toolClass,
        TimeoutSeconds = timeoutSeconds,
    };

    public static PluginProfile Kgsm(params ProfileTool[] tools) => new()
    {
        Id = "kgsm",
        Version = "1.0.0",
        PromptAppendix = "You manage game servers.",
        Tools = tools.Length > 0 ? tools : [Tool("get_status")],
    };
}

/// <summary>One frame of an event stream.</summary>
internal sealed record Frame(string Event, long? Id, JsonElement Data)
{
    public string Type => Data.GetProperty("type").GetString()!;

    public long Seq => Data.GetProperty("seq").GetInt64();

    public string? Str(string name) => Data.TryGetProperty(name, out var value) ? value.GetString() : null;

    public long Long(string name) => Data.GetProperty(name).GetInt64();
}

/// <summary>An open event stream, read a frame at a time.</summary>
internal sealed class SseStream : IAsyncDisposable
{
    private static readonly TimeSpan PatienceFor = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    private readonly CancellationTokenSource _abort;

    private SseStream(HttpClient client, HttpResponseMessage response, StreamReader reader, CancellationTokenSource abort)
    {
        _client = client;
        _response = response;
        _reader = reader;
        _abort = abort;
    }

    public System.Net.HttpStatusCode Status => _response.StatusCode;

    public HttpResponseMessage Response => _response;

    public static async Task<SseStream> OpenAsync(HttpClient client, HttpRequestMessage request)
    {
        // Cancelling the token is how a test client goes away: the test server aborts the request.
        var abort = new CancellationTokenSource();
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, abort.Token);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
        return new SseStream(client, response, reader, abort);
    }

    /// <summary>The next frame; null when the stream ended.</summary>
    public async Task<Frame?> NextAsync(TimeSpan? patience = null)
    {
        using var timeout = new CancellationTokenSource(patience ?? PatienceFor);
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
                return new Frame(name, id, JsonDocument.Parse(data ?? "{}").RootElement.Clone());
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("id: ", StringComparison.Ordinal)) id = long.Parse(line[4..]);
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
    }

    /// <summary>Every frame up to the end of the stream.</summary>
    public async Task<List<Frame>> ReadToEndAsync()
    {
        var frames = new List<Frame>();
        while (await NextAsync() is { } frame)
            frames.Add(frame);
        return frames;
    }

    /// <summary>Reads frames until one of <paramref name="type"/>; the frames before it come back with it.</summary>
    public async Task<(Frame Found, List<Frame> Before)> UntilAsync(string type)
    {
        var before = new List<Frame>();
        while (await NextAsync() is { } frame)
        {
            if (frame.Type == type)
                return (frame, before);
            before.Add(frame);
        }

        throw new InvalidOperationException($"The stream ended without a {type} frame; saw: {string.Join(", ", before.Select(f => f.Type))}");
    }

    public async ValueTask DisposeAsync()
    {
        await _abort.CancelAsync();
        _reader.Dispose();
        _response.Dispose();
        _client.Dispose();
        _abort.Dispose();
    }
}
