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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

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

    public bool Unanswered { get; set; }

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
/// The harness over a scripted model, on a test server, with a prompts directory and a database of its own. One that is
/// <c>listening</c> is served by the program's own server on a socket in its root, whose stop waits for the requests that are open:
/// for an hour, so a stop that ends waited for none it should not have.
/// </summary>
internal sealed class HarnessFixture : IAsyncDisposable
{

    private readonly WebApplication _app;
    private readonly string? _socket;

    public HarnessFixture(
        IReadOnlyDictionary<string, string?>? settings = null,
        string model = "test-model",
        Action<WebApplicationBuilder>? configure = null,
        FakeSpeechBackend? speech = null,
        bool listening = false)
    {
        Speech = speech;
        Root = Path.Combine(Path.GetTempPath(), "harness-" + Guid.NewGuid().ToString("N"));
        _socket = listening ? Path.Combine(Root, "h.sock") : null;
        PromptsDirectory = Path.Combine(Root, "prompts");
        Directory.CreateDirectory(PromptsDirectory);
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.generic.md"), "BASE-DEFAULT");
        File.WriteAllText(Path.Combine(PromptsDirectory, "base.gemma4-12b.md"), "BASE-GEMMA");
        File.WriteAllText(Path.Combine(PromptsDirectory, "helper.md"), "HELPER");

        var configuration = new Dictionary<string, string?>
        {

            // Two agents with no server of their own: their tools are run by an app the harness is in.
            ["Assistant:Agents:kgsm:Name"] = "KGSM",
            ["Assistant:Agents:movies:Name"] = "Movies",
            ["Harness:PromptsDirectory"] = PromptsDirectory,
            ["Harness:BackendCheckInterval"] = "00:00:00",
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
            ["Harness:PastConversations:IndexInterval"] = "00:00:00",
            ["Harness:PastConversations:Gate"] = "0.70",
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
            if (_socket is null)
                builder.WebHost.UseTestServer();
            else
                builder.WebHost.UseUrls("http://unix:" + _socket);
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromHours(1));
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
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(Clock);
            if (speech is not null)
            {
                builder.Services.RemoveAll<ISpeechBackend>();
                builder.Services.AddSingleton<ISpeechBackend>(speech);
            }

            configure?.Invoke(builder);
        });
        _app.Services.GetRequiredService<TheKrystalShip.Harness.Turns.TurnManager>().HostAsked += (_, call) =>
        {
            lock (_handed)
                _handed.Add(call);
        };
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public string Root { get; }

    /// <summary>The speech daemon the harness was given; null when it has none.</summary>
    public FakeSpeechBackend? Speech { get; }

    public string PromptsDirectory { get; }

    /// <summary>The clock the harness keeps.</summary>
    public FixedClock Clock { get; } = new();

    public FakeScheduler Scheduler { get; } = new();

    public FakeTopology Topology { get; } = new();

    public FakeImages Images { get; } = new();

    public FakeTokenCounter Counter { get; } = new();

    public IServiceProvider Services => _app.Services;

    /// <summary>The harness itself, as an agent of the Agent Client Protocol and a host that embeds it call it.</summary>
    public LocalHarness Core => Services.GetRequiredService<LocalHarness>();

    /// <summary>The person deletes one of their conversations.</summary>
    public async Task DeleteConversationAsync(string subject, string conversationId, string agent = "kgsm") =>
        (await Core.DeleteConversationAsync(agent, subject, conversationId, CancellationToken.None)).Should().BeNull();

    /// <summary>The person allows something in one of their conversations, or takes that back.</summary>
    public async Task<ConversationRuleList> AllowAsync(
        string subject, string conversationId, string permission, bool allowed = true, string agent = "kgsm")
    {
        var set = await Core.SetConversationRuleAsync(
            agent, subject, conversationId, new ConversationRulePost { Permission = permission, Allowed = allowed }, CancellationToken.None);
        set.Refusal.Should().BeNull();
        return set.Value!;
    }

    /// <summary>A client of the harness, acting for <paramref name="agent"/>; null names none.</summary>
    public HttpClient Client(string? agent = "kgsm")
    {
        var client = _socket is null ? _app.GetTestClient() : LocalAddress.Client("unix:" + _socket, Timeout.InfiniteTimeSpan);
        if (agent is not null)
            client.DefaultRequestHeaders.Add(AgentScope.AgentHeader, agent);
        return client;
    }

    /// <summary>A client of the harness that marks its caller an operator of the host, as the front does the knowledge's routes.</summary>
    public HttpClient OperatorClient(string? agent = "kgsm", string subject = "operator-1")
    {
        var client = Client(agent);
        client.DefaultRequestHeaders.Add(HarnessRoutes.OperatorHeader, Uri.EscapeDataString(subject));
        return client;
    }

    /// <summary>One pass of the knowledge's runner over the agent, as the sweep makes it: sources read, passages embedded.</summary>
    public Task<TheKrystalShip.Harness.Knowledge.KnowledgePass> RunKnowledgeAsync(string agent = "kgsm") =>
        Services.GetRequiredService<LocalHarness>().KnowledgePassAsync(agent, 0, null, CancellationToken.None);

    /// <summary>Registers <paramref name="profile"/> as an agent's, in process, and returns its hash.</summary>
    public async Task<string> RegisterAsync(PluginProfile profile, string? agent = null)
    {
        var registered = await Services.GetRequiredService<LocalHarness>().RegisterProfileAsync(
            agent ?? profile.Id, profile, CancellationToken.None);
        registered.Refusal.Should().BeNull();
        return registered.Value!;
    }

    /// <summary>A page of a person's at an agent. What it says of itself may be changed by <paramref name="opened"/>.</summary>
    public async Task<Page> PageAsync(string subject = "user-1", string agent = "kgsm", Func<AcpOpening, AcpOpening>? opened = null)
    {
        System.Net.WebSockets.WebSocket connection;
        if (_socket is null)
        {
            var sockets = _app.GetTestServer().CreateWebSocketClient();
            sockets.ConfigureRequest = request => request.Headers[AgentScope.AgentHeader] = agent;
            connection = await sockets.ConnectAsync(new Uri(_app.GetTestServer().BaseAddress, HarnessRoutes.Acp), CancellationToken.None);
        }
        else
        {
            connection = await AcpSocket.ConnectAsync(Client(agent: null), agent, CancellationToken.None);
        }

        var socket = new AcpSocket(connection);
        var opening = new AcpOpening { Subject = subject, DisplayName = "Una", Surface = true };
        await socket.OpenAsync(opened?.Invoke(opening) ?? opening, CancellationToken.None);
        var page = new Page(this, socket, agent);
        await page.Surface.Client.HelloAsync("test", CancellationToken.None);
        return page;
    }

    /// <summary>
    /// Sends a message from a page that is opened for it. The turn runs under the agent's profile that was registered last, which
    /// <paramref name="hash"/> names.
    /// </summary>
    public async Task<Turn> OpenTurnAsync(
        string? hash,
        string messageId = "m1",
        string prompt = "hello",
        string conversation = "c1",
        string agent = "kgsm",
        string subject = "user-1",
        AcpTerms? terms = null,
        IReadOnlyList<string>? files = null,
        Func<AcpOpening, AcpOpening>? opened = null)
    {
        if (hash is not null)
            Services.GetRequiredService<TheKrystalShip.Harness.Profiles.ProfileRegistry>().Current(agent)?.Hash.Should().Be(hash, "a turn runs under the profile the agent registered last");
        var page = await PageAsync(subject, agent, opened);
        try
        {
            var turn = await page.SayAsync(prompt, conversation, messageId, terms, files);
            return new Turn(this, page, agent, turn.Told, turn.Held) { OwnsPage = true };
        }
        catch
        {
            await page.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts the turn of an input that waits in a conversation's inbox, as the harness's driver does, and shows it on a page.</summary>
    public async Task<Turn> StartWorkAsync(QueuedWork work, string agent = "kgsm")
    {
        var started = await Core.StartWorkAsync(agent, work, CancellationToken.None);
        started.Refusal.Should().BeNull();
        var page = await PageAsync(work.Subject, agent);
        var turn = await page.ShowAsync(started.Value!.TurnId, work.ConversationId);
        return new Turn(this, page, agent, turn.Told, held: false) { OwnsPage = true };
    }

    private Page? _mine;

    /// <summary>The one page the person holds open for as long as the test runs, which they speak on.</summary>
    public async Task<Page> MineAsync() => _mine ??= await PageAsync();

    /// <summary>A page of a person's that is told what happens to them.</summary>
    public async Task<Page> FollowAsync(string subject = "user-1", string agent = "kgsm")
    {
        var page = await PageAsync(subject, agent);
        await page.FollowAsync();
        return page;
    }

    /// <summary>The person answers an ask of a turn of theirs from somewhere that does not show the turn, as a notification's button does.</summary>
    /// <exception cref="AcpRefusedException">The harness refuses it.</exception>
    public async Task AnswerAskAsync(
        string turnId, string requestId, string reply, string? words = null, string? source = null, string subject = "user-1", string agent = "kgsm")
    {
        await using var page = await PageAsync(subject, agent, o => o with { Watches = true });
        await page.Surface.ReplyAsync(
            new AskAnswer { TurnId = turnId, RequestId = requestId, Reply = reply, Message = words, Source = source }, CancellationToken.None);
    }

    /// <summary>An app says how a change that it made ended.</summary>
    public Task RecordChangeAsync(string conversationId, string handle, string status, string? result = null, string subject = "user-1") =>
        Core.RecordChangeAsync("kgsm", subject, conversationId, handle, status, result, CancellationToken.None);

    /// <summary>The person keeps a change, or takes it back.</summary>
    /// <exception cref="AcpRefusedException">The harness refuses it.</exception>
    public async Task<TheKrystalShip.Agent.Contracts.ConfirmationResolution> DecideAsync(
        string conversationId, string handle, string decision, string subject = "user-1", string agent = "kgsm", string? timeZone = null)
    {
        await using var page = await PageAsync(subject, agent, o => o with { TimeZone = timeZone });
        return await page.Surface.DecideAsync(
            new ChangeDecision { ConversationId = conversationId, Handle = handle, Decision = decision }, CancellationToken.None);
    }

    private readonly List<HostCall> _handed = [];
    private readonly HashSet<HostCall> _taken = new(ReferenceEqualityComparer.Instance);

    /// <summary>Every call of the turn's that was handed to the agent's own app.</summary>
    public IReadOnlyList<HostCall> Handed(string turnId)
    {
        lock (_handed)
            return [.. _handed.Where(c => c.TurnId == turnId)];
    }

    /// <summary>The next call of the turn's that the agent's own app is to run.</summary>
    public async Task<HostCall> CalledAsync(string turnId)
    {
        HostCall? next = null;
        await Eventually.Holds(() =>
        {
            lock (_handed)
                return (next = _handed.FirstOrDefault(c => c.TurnId == turnId && !_taken.Contains(c))) is not null && _taken.Add(next);
        }, "the turn calls a tool of the app's");
        return next!;
    }

    /// <summary>What the harness says when it refuses what <paramref name="act"/> asks.</summary>
    public static async Task<AcpRefusedException> RefusedAsync(Func<Task> act) => (await act.Should().ThrowAsync<AcpRefusedException>()).Which;

    /// <summary>Starts a turn as an app that embeds the harness does, and shows it on a page.</summary>
    public async Task<Turn> StartTurnAsync(
        string? hash, Action<TurnRequest> shape, string messageId = "m1", string prompt = "hello", string conversation = "c1", string agent = "kgsm")
    {
        var request = new TurnRequest
        {
            MessageId = messageId, ProfileHash = hash ?? "", ConversationId = conversation, Prompt = prompt,
            Person = new TurnPerson { Subject = "user-1", DisplayName = "Una" },
        };
        shape(request);
        var started = await Core.StartTurnAsync(agent, request, CancellationToken.None);
        if (started.Refusal is { } refusal)
            throw new AcpRefusedException(StatusOf(refusal.Error), refusal.Error, string.Join(' ', [refusal.Message, .. refusal.Problems ?? []]));
        var page = await PageAsync(request.Person.Subject, agent);
        var turn = await page.ShowAsync(started.Value!.TurnId, conversation);
        return new Turn(this, page, agent, turn.Told, started.Value.Held is not null) { OwnsPage = true };
    }

    /// <summary>The result of a call, given as the in-process host that owns the tool gives it; the answer is what its HTTP route answered.</summary>
    public Task<HttpResponseMessage> PostResultAsync(string turnId, string callId, ToolResultPost post, string agent = "kgsm") =>
        Task.FromResult(Answer(Services.GetRequiredService<LocalHarness>().AnswerTool(agent, turnId, callId, post)));

    /// <summary>A step of a running call, reported as the in-process host that owns the tool reports it.</summary>
    public Task<HttpResponseMessage> PostProgressAsync(string turnId, string callId, string text, string agent = "kgsm") =>
        Task.FromResult(Answer(Services.GetRequiredService<LocalHarness>().ReportProgress(agent, turnId, callId, text)));

    /// <summary>A running call asks whether it may go on, as the in-process host that owns the tool asks.</summary>
    public async Task<HttpResponseMessage> AskAsync(string turnId, string callId, PermissionAskPost post, string agent = "kgsm")
    {
        var asked = await Services.GetRequiredService<LocalHarness>().AskAsync(
            agent, turnId, callId, post, CancellationToken.None);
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
        HarnessErrors.CallClosed or HarnessErrors.InputUnknown => 409,
        _ => 400,
    };

    /// <summary>
    /// Stops a running turn as a harness shutting down stops it, the one way a turn is given up without its person
    /// stopping it: a turn that wrote steps stays unfinished.
    /// </summary>
    public void Abandon(string turnId, string plugin = "kgsm") =>
        Services.GetRequiredService<TheKrystalShip.Harness.LocalHarness>().Find(plugin, turnId)!.CancelAbandoned();

    /// <summary>Stops the harness as its host does; the task ends when it has stopped.</summary>
    public Task StopAsync() => _app.StopAsync();

    public async ValueTask DisposeAsync()
    {
        if (_mine is not null)
            await _mine.DisposeAsync();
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
