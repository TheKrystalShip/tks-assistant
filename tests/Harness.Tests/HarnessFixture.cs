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
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The identity provider as the harness's tests see it: every person holds every agent's product, unless a test narrows what
/// <see cref="Holds"/> says. It answers nothing else.
/// </summary>
internal sealed class FakeAuth : HttpMessageHandler
{
    /// <summary>The applications a person holds.</summary>
    public Func<string, IReadOnlyList<string>> Holds { get; set; } = _ => ["kgsm", "cinema"];

    /// <summary>How many times the entitlement lookup was asked.</summary>
    public int Lookups { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath != "/assistant/entitlements")
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

        Lookups++;
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
        var subject = body.GetProperty("subject").GetString()!;
        var applications = string.Join(",", Holds(subject).Select(id => $$"""{"id":"{{id}}","name":"{{id}}","audience":"{{id}}","action":"{{id}}:assistant.use"}"""));
        return new HttpResponseMessage { Content = new StringContent($$"""{"subject":"{{subject}}","applications":[{{applications}}]}""", Encoding.UTF8, "application/json") };
    }
}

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

/// <summary>
/// A token counter that counts a token per three characters, plus a few for each message's wrapping, so a count is
/// predictable and adds up as the interface says. Unavailable when a test says the backend cannot count.
/// </summary>
internal sealed class FakeTokenCounter : ILlmTokenCounter
{
    public const int Wrapping = 4;
    public const int Opening = 2;

    public bool Unavailable { get; set; }

    /// <summary>What the last request counted asked the figures to describe.</summary>
    public TokenCountBasis? Basis { get; private set; }

    public static int OfMessage(LlmMessage message, int index) =>
        Wrapping + (TokenCalibration.Characters(message) + 2) / 3 + (index == 0 ? Opening : 0);

    public static int OfTool(LlmToolDefinition tool) => (TokenCalibration.Characters(tool) + 2) / 3;

    public Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default)
    {
        Basis = request.Basis;
        if (Unavailable)
            return Task.FromResult<TokenCount?>(null);

        var messages = request.Messages.Select(OfMessage).ToList();
        var tools = (request.Tools ?? []).Select(OfTool).ToList();
        var prefixes = request.Itemized ? (request.SystemPrefixes ?? []).Select(o => (o + 2) / 3).ToList() : [];
        return Task.FromResult<TokenCount?>(new TokenCount(
            messages.Sum() + tools.Sum(), request.Itemized ? messages : [], request.Itemized ? tools : [], prefixes));
    }
}

/// <summary>A clock that stands still until a test moves it, in UTC wherever the tests run.</summary>
internal sealed class FixedClock : TimeProvider
{
    private TimeSpan _moved;

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero) + _moved;

    /// <summary>Moves the clock on.</summary>
    public void Advance(TimeSpan by) => _moved += by;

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
        KeysPath = Path.Combine(Root, "front-keys");
        Directory.CreateDirectory(PromptsDirectory);
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.generic.md"), "BASE-DEFAULT");
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.gemma4-12b.md"), "BASE-GEMMA");
        File.WriteAllText(KeysPath, $"# the front's keys, one per agent the tests drive\n\nkgsm {KgsmKey}\nmovies {MoviesKey}\n");

        var configuration = new Dictionary<string, string?>
        {
            ["Harness:FrontKeysPath"] = KeysPath,

            // Two agents with no server of their own: their tools reach an in-process host as tool.called frames.
            ["Assistant:Auth:Address"] = "http://auth.test",
            ["Assistant:Agents:kgsm:Name"] = "KGSM",
            ["Assistant:Agents:kgsm:Application"] = "kgsm",
            ["Assistant:Agents:movies:Name"] = "Movies",
            ["Assistant:Agents:movies:Application"] = "cinema",
            ["Assistant:GrantsPath"] = Path.Combine(Root, "grants.db"),
            ["Harness:PromptsDirectory"] = PromptsDirectory,
            ["Harness:BackendCheckInterval"] = "00:00:00",
            ["Harness:Heartbeat"] = "00:00:20",
            // The background embedding of the memory stays off: a test that embeds asks for it itself.
            ["Harness:MemoryEmbedInterval"] = "00:00:00",
            // The tests' embedders are models no floor is shipped for: the deployment's own floors.
            ["Harness:MemoryMatchFloor"] = "0.70",
            ["Harness:KnowledgeMatchFloor"] = "0.70",
            ["Harness:KnowledgeFileFloor"] = "0.70",
            ["Harness:KnowledgePictureFloor"] = "0.70",
            // The runner's passes happen when a test asks for one.
            ["Harness:KnowledgeReadInterval"] = "00:00:00",
            ["Harness:MemoryReadInterval"] = "00:00:00",
            ["Conversation:DatabasePath"] = Path.Combine(Root, "state.db"),
            ["Llm:Model"] = model,

            // Speech is off unless a test brings a daemon of its own: the real socket is never opened.
            ["Speech:Enabled"] = speech is null ? "false" : "true",
            ["Speech:SocketPath"] = Path.Combine(Root, "no-voice.sock"),
            // The card's broker is never the host's own: a test that needs one brings a fake.
            ["Card:SocketPath"] = Path.Combine(Root, "no-gpu.sock"),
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
            builder.Services.RemoveAll<ILlmTokenCounter>();
            builder.Services.AddSingleton<ILlmTokenCounter>(Counter);
            builder.Services.RemoveAll<AuthClient>();
            builder.Services.AddSingleton(provider =>
                new AuthClient(new HttpClient(Auth), provider.GetRequiredService<IOptions<AssistantOptions>>()));
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(Clock);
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

    /// <summary>The identity provider the harness asks: every person holds every agent unless a test says otherwise.</summary>
    public FakeAuth Auth { get; } = new();

    /// <summary>The clock the harness keeps.</summary>
    public FixedClock Clock { get; } = new();

    public FakeScheduler Scheduler { get; } = new();

    public FakeTopology Topology { get; } = new();

    public FakeImages Images { get; } = new();

    public FakeTokenCounter Counter { get; } = new();

    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// A client for the front, acting for the agent <paramref name="key"/> names (<see cref="KgsmKey"/> is the agent
    /// <c>kgsm</c>, <see cref="MoviesKey"/> is <c>movies</c>); null sends no key.
    /// </summary>
    public HttpClient Client(string? key = KgsmKey, string? agent = null)
    {
        var client = _app.GetTestClient();
        if (key is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        agent ??= key == MoviesKey ? "movies" : "kgsm";
        client.DefaultRequestHeaders.Add(FrontAuthentication.AgentHeader, agent);
        return client;
    }

    /// <summary>A client for the front that marks its caller an operator of the host, as the front does the knowledge's routes.</summary>
    public HttpClient OperatorClient(string? key = KgsmKey, string? agent = null, string subject = "operator-1")
    {
        var client = Client(key, agent);
        client.DefaultRequestHeaders.Add(HarnessRoutes.OperatorHeader, Uri.EscapeDataString(subject));
        return client;
    }

    /// <summary>One pass of the knowledge's runner over the agent, as the sweep makes it: sources read, passages embedded.</summary>
    public Task<TheKrystalShip.Harness.Knowledge.KnowledgePass> RunKnowledgeAsync(string agent = "kgsm") =>
        Services.GetRequiredService<LocalHarness>().KnowledgePassAsync(agent, 0, null, CancellationToken.None);

    /// <summary>Registers <paramref name="profile"/> as an agent's, in process, and returns its hash.</summary>
    public async Task<string> RegisterAsync(PluginProfile profile, string? key = KgsmKey)
    {
        var registered = await Services.GetRequiredService<LocalHarness>().RegisterProfileAsync(
            key == MoviesKey ? "movies" : profile.Id, profile, CancellationToken.None);
        registered.Refusal.Should().BeNull();
        return registered.Value!;
    }

    /// <summary>Opens a turn and returns its stream.</summary>
    public Task<SseStream> OpenTurnAsync(
        string hash,
        string messageId = "m1",
        string prompt = "hello",
        string conversation = "c1",
        string? key = KgsmKey,
        Action<TurnRequest>? shape = null,
        string? agent = null)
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
            Client(key, agent),
            new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.Turns)
            {
                Content = JsonContent.Create(request, AgentContractsJsonContext.Default.TurnRequest),
            });
    }

    public Task<SseStream> ReattachAsync(string turnId, long after = 0, string? key = KgsmKey) =>
        SseStream.OpenAsync(Client(key), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.Events(turnId, after)));

    /// <summary>The result of a call, given as the in-process host that owns the tool gives it; the answer is what its HTTP route answered.</summary>
    public Task<HttpResponseMessage> PostResultAsync(string turnId, string callId, ToolResultPost post, string? key = KgsmKey) =>
        Task.FromResult(Answer(Services.GetRequiredService<LocalHarness>().AnswerTool(key == MoviesKey ? "movies" : "kgsm", turnId, callId, post)));

    /// <summary>A step of a running call, reported as the in-process host that owns the tool reports it.</summary>
    public Task<HttpResponseMessage> PostProgressAsync(string turnId, string callId, string text, string? key = KgsmKey) =>
        Task.FromResult(Answer(Services.GetRequiredService<LocalHarness>().ReportProgress(key == MoviesKey ? "movies" : "kgsm", turnId, callId, text)));

    /// <summary>A running call asks whether it may go on, as the in-process host that owns the tool asks.</summary>
    public async Task<HttpResponseMessage> AskAsync(string turnId, string callId, PermissionAskPost post, string? key = KgsmKey)
    {
        var asked = await Services.GetRequiredService<LocalHarness>().AskAsync(
            key == MoviesKey ? "movies" : "kgsm", turnId, callId, post, CancellationToken.None);
        return asked.Refusal is { } refusal
            ? Answer(refusal)
            : new HttpResponseMessage { Content = JsonContent.Create(asked.Value!, AgentContractsJsonContext.Default.PermissionDecision) };
    }

    private static HttpResponseMessage Answer(HarnessError? refusal) =>
        refusal is null
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NoContent)
            : new HttpResponseMessage((System.Net.HttpStatusCode)StatusOf(refusal.Error))
            {
                Content = JsonContent.Create(refusal, AgentContractsJsonContext.Default.HarnessError),
            };

    private static int StatusOf(string error) => error switch
    {
        HarnessErrors.TurnUnknown or HarnessErrors.CallUnknown => 404,
        HarnessErrors.CallClosed => 409,
        _ => 400,
    };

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
