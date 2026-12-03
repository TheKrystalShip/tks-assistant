using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Harness;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>The identity provider the harness meets, on a loopback port this test owns: it starts grants and answers who holds which agent.</summary>
internal sealed class LoopbackAuth : IAsyncDisposable
{
    private readonly WebApplication _app;

    public LoopbackAuth()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapPost("/assistant/entitlements", (RequestDelegate)(http => Answer(http,
            """{"subject":"anyone","applications":[{"id":"galley","name":"galley","audience":"galley-api","action":"galley:assistant.use"},{"id":"kgsm","name":"kgsm","audience":"kgsm-cluster","action":"kgsm:assistant.use"}]}""")));
        _app.MapPost("/token", (RequestDelegate)(http => Answer(http,
            """{"access_token":"grant-1","issued_token_type":"urn:ietf:params:oauth:token-type:refresh_token","token_type":"N_A","expires_in":3600,"refresh_token":"grant-1"}""")));
        _app.StartAsync().GetAwaiter().GetResult();
        Address = _app.Urls.First();
    }

    public string Address { get; }

    private static async Task Answer(HttpContext http, string json)
    {
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(json);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>A model that says what it is told to, one reply per request.</summary>
internal sealed class ScriptedModel : IBackendScheduler
{
    public List<IReadOnlyList<LlmMessage>> Requests { get; } = [];

    public string Reply { get; set; } = "Hello from the model.";

    public Task<Result<LlmResponse>> ChatAsync(
        string? family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success(new LlmResponse(Reply, [], new LlmUsage(12, 3, 4096))));

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        string? family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        lock (Requests)
            Requests.Add([.. messages]);
        yield return new LlmStreamChunk(Reply, null, false);
        yield return new LlmStreamChunk(null, null, true, new LlmUsage(100, 20, 4096));
        await Task.CompletedTask;
    }

    public Task<Result<bool>> WarmAsync(
        string family, string systemPrompt, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success(true));

    public Task<Result<bool>> WarmConversationAsync(
        string family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success(true));

    public Task CheckBackendAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public SchedulerState State => new([], new Dictionary<string, int>(), 0, 0, 0, null, new Dictionary<string, DateTimeOffset>());
}

internal sealed class StillTopology : IBackendTopology
{
    public int Slots => 0;

    public long Epoch => 0;

    public DateTimeOffset? LastRestartSeen => null;

    public Task RefreshAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void ReportUnreachable()
    {
    }
}

internal sealed class WideWindow : ILlmContextWindow
{
    public int Current => 1_000_000;

    public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
}

internal sealed class NoImages : ILlmImageInput
{
    public ImageInput Current => ImageInput.None;

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
}

/// <summary>The real harness, in process over a scripted model, with two agents that have no server of their own.</summary>
internal sealed class InProcessHarness : IAsyncDisposable
{
    public const string FrontKey = "front-key-for-tests";

    private readonly WebApplication _app;
    private readonly LoopbackAuth _auth = new();

    public InProcessHarness()
    {
        Root = Path.Combine(Path.GetTempPath(), "e2e-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "prompts"));
        File.WriteAllText(Path.Combine(Root, "prompts", "base.generic.md"), "BASE-DEFAULT");
        File.WriteAllText(Path.Combine(Root, "prompts", "base.gemma4-12b.md"), "BASE-GEMMA");
        File.WriteAllText(Path.Combine(Root, "front-keys"), $"front {FrontKey}\n");

        var configuration = new Dictionary<string, string?>
        {
            ["Harness:FrontKeysPath"] = Path.Combine(Root, "front-keys"),
            ["Harness:PromptsDirectory"] = Path.Combine(Root, "prompts"),
            ["Harness:BackendCheckInterval"] = "00:00:00",
            ["Assistant:Auth:Address"] = _auth.Address,
            ["Assistant:Background"] = "false",
            ["Assistant:GrantsPath"] = Path.Combine(Root, "grants.db"),
            ["Assistant:Agents:galley:Name"] = "Galley",
            ["Assistant:Agents:galley:Application"] = "galley",
            ["Assistant:Agents:kgsm:Name"] = "KGSM",
            ["Assistant:Agents:kgsm:Application"] = "kgsm",
            ["Conversation:DatabasePath"] = Path.Combine(Root, "state.db"),
            ["Llm:Model"] = "test-model",
            ["Speech:Enabled"] = "false",
        };

        _app = HarnessHost.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(configuration);
            builder.Services.RemoveAll<IBackendScheduler>();
            builder.Services.AddSingleton<IBackendScheduler>(Model);
            builder.Services.RemoveAll<IBackendTopology>();
            builder.Services.AddSingleton<IBackendTopology>(new StillTopology());
            builder.Services.RemoveAll<ILlmContextWindow>();
            builder.Services.AddSingleton<ILlmContextWindow>(new WideWindow());
            builder.Services.RemoveAll<ILlmImageInput>();
            builder.Services.AddSingleton<ILlmImageInput>(new NoImages());
        });
        _app.StartAsync().GetAwaiter().GetResult();

        var harness = _app.Services.GetRequiredService<LocalHarness>();
        foreach (var agent in new[] { "galley", "kgsm" })
            harness.RegisterProfileAsync(agent, new PluginProfile { Id = agent, Version = "1", PromptAppendix = $"You are the {agent} assistant." }, CancellationToken.None)
                .GetAwaiter().GetResult().Refusal.Should().BeNull();
    }

    public string Root { get; }

    public ScriptedModel Model { get; } = new();

    /// <summary>The front's client of this harness: its requests go to the harness's server in process.</summary>
    public HarnessClient ClientFor(IOptions<FrontOptions> options) =>
        new(new HttpClient(_app.GetTestServer().CreateHandler()) { BaseAddress = new Uri("http://harness.test") }, options);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _auth.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class EndToEndTests
{
    [Fact]
    public async Task A_turn_is_relayed_from_a_sites_token_through_the_front_to_the_harness_and_back()
    {
        await using var harness = new InProcessHarness();
        await using var fx = new FrontFixture(
            new Dictionary<string, string?> { ["Front:Harness:Key"] = InProcessHarness.FrontKey },
            builder =>
            {
                builder.Services.RemoveAll<HarnessClient>();
                builder.Services.AddSingleton(provider => harness.ClientFor(provider.GetRequiredService<IOptions<FrontOptions>>()));
            });
        harness.Model.Reply = "Hello from the galley assistant.";
        var galley = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        // The page asks for another agent in every way it can; the site's token decides.
        galley.DefaultRequestHeaders.Add("X-Assistant-Agent", "kgsm");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/turn?agent=kgsm")
        {
            Content = RelayTests.Json("""{"prompt":"hello there","conversationId":"c1","messageId":"m1"}"""),
        };
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await galley.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stream = await response.Content.ReadAsStringAsync();
        stream.Should().Contain("event: turn.admitted").And.Contain("event: text.delta").And.Contain("Hello from the galley assistant.");
        stream.Should().Contain("event: turn.final");
        harness.Model.Requests.Should().ContainSingle();

        // The harness filed the conversation under the galley agent and the person; the kgsm agent holds none of it.
        var own = await galley.GetFromJsonAsync("/conversations", AgentContractsJsonContext.Default.ConversationList);
        own!.Conversations.Select(c => c.Id).Should().Equal("c1");

        var kgsm = fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience));
        var other = await kgsm.GetFromJsonAsync("/conversations", AgentContractsJsonContext.Default.ConversationList);
        other!.Conversations.Should().BeEmpty();

        // The grant was handed over on first sight, so the harness holds it.
        var grant = await fx.Services.GetRequiredService<HarnessClient>().GrantAsync("una", CancellationToken.None);
        grant.Active.Should().BeTrue();
    }

    [Fact]
    public async Task A_buffered_turn_is_answered_with_the_reply()
    {
        await using var harness = new InProcessHarness();
        await using var fx = new FrontFixture(
            new Dictionary<string, string?> { ["Front:Harness:Key"] = InProcessHarness.FrontKey },
            builder =>
            {
                builder.Services.RemoveAll<HarnessClient>();
                builder.Services.AddSingleton(provider => harness.ClientFor(provider.GetRequiredService<IOptions<FrontOptions>>()));
            });
        harness.Model.Reply = "Four.";

        var answer = await fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience))
            .PostAsync("/turn", RelayTests.Json("""{"prompt":"2+2?"}"""));

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await answer.Content.ReadFromJsonAsync(FrontJsonContext.Default.TurnAnswerBody))!.Text.Should().Be("Four.");
    }
}
