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
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Harness;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Assistant.Front.Tests;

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
    private readonly WebApplication _app;

    /// <param name="root">Where another harness kept its things, whose restart this one is; null starts anew.</param>
    /// <param name="clock">What the harness reads the time from; null is the machine's clock.</param>
    public InProcessHarness(string? root = null, TimeProvider? clock = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "e2e-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "prompts"));
        File.WriteAllText(Path.Combine(Root, "prompts", "base.generic.md"), "BASE-DEFAULT");
        File.WriteAllText(Path.Combine(Root, "prompts", "base.gemma4-12b.md"), "BASE-GEMMA");

        var configuration = new Dictionary<string, string?>
        {
            ["Harness:PromptsDirectory"] = Path.Combine(Root, "prompts"),
            ["Harness:BackendCheckInterval"] = "00:00:00",
            ["Assistant:Background"] = "false",
            ["Assistant:Agents:galley:Name"] = "Galley",
            ["Assistant:Agents:kgsm:Name"] = "KGSM",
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
            if (clock is not null)
            {
                builder.Services.RemoveAll<TimeProvider>();
                builder.Services.AddSingleton(clock);
            }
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
    public HarnessClient Client() => new(new HttpClient(Handler()) { BaseAddress = new Uri("http://localhost") });

    /// <summary>What answers a request as this harness.</summary>
    public HttpMessageHandler Handler() => _app.GetTestServer().CreateHandler();

    /// <summary>Tells every reader of the person's events that a conversation started, as the harness does.</summary>
    public async Task StartConversationAsync(string agent, string subject, string id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.Conversations(subject))
        {
            Content = JsonContent.Create(new StartConversationRequest { ConversationId = id }, AgentContractsJsonContext.Default.StartConversationRequest),
        };
        request.Headers.Add(HarnessClient.AgentHeader, agent);
        using var client = _app.GetTestClient();
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    /// <summary>Stops the harness as its host does, and leaves what it kept for the one that follows.</summary>
    public Task StopAsync() => _app.StopAsync();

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

/// <summary>The address of a harness that is restarted: answered by the one that runs, refused while none does.</summary>
internal sealed class RestartedHarness : HttpMessageHandler
{
    private volatile HttpMessageInvoker? _running;

    public void Runs(InProcessHarness? harness) => _running = harness is null ? null : new HttpMessageInvoker(harness.Handler());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _running is { } running ? running.SendAsync(request, cancellationToken) : throw new HttpRequestException("Connection refused");
}

public class EndToEndTests
{
    [Fact]
    public async Task A_sites_events_go_on_over_a_restart_of_the_harness_and_what_happened_meanwhile_is_told()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        await using var first = new InProcessHarness(clock: clock);
        var address = new RestartedHarness();
        address.Runs(first);
        await using var fx = new FrontFixture(
            null,
            builder =>
            {
                builder.Services.RemoveAll<HarnessClient>();
                builder.Services.AddSingleton(new HarnessClient(new HttpClient(address) { BaseAddress = new Uri("http://localhost") }));
            });
        var site = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        await using var before = await SiteStream.OpenAsync(site);
        await first.StartConversationAsync("galley", "una", "before");
        var last = (await before.NextAsync())!;
        last.Data.Should().Contain("\"before\"");

        address.Runs(null);
        await first.StopAsync();
        (await before.NextAsync()).Should().BeNull("a site whose stream has nothing behind it is told, and comes back");

        // More happens in the new harness than the old one had numbered, before the site is back.
        clock.Advance(TimeSpan.FromSeconds(1));
        await using var second = new InProcessHarness(first.Root, clock);
        address.Runs(second);
        foreach (var id in new[] { "one", "two", "three" })
            await second.StartConversationAsync("galley", "una", id);

        await using var after = await SiteStream.OpenAsync(site, last.Id);
        (await after.NextAsync())!.Event.Should().Be(FrameTypes.LogGap);
        foreach (var id in new[] { "one", "two", "three" })
            (await after.NextAsync())!.Data.Should().Contain($"\"{id}\"");
    }

    [Fact]
    public async Task A_turn_is_relayed_from_a_sites_token_through_the_front_to_the_harness_and_back()
    {
        await using var harness = new InProcessHarness();
        await using var fx = new FrontFixture(
            null,
            builder =>
            {
                builder.Services.RemoveAll<HarnessClient>();
                builder.Services.AddSingleton(harness.Client());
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

        // The grant was started on first sight, so the front holds it.
        fx.Services.GetRequiredService<GrantBook>().Holds("una").Should().BeTrue();
    }

    [Fact]
    public async Task A_buffered_turn_is_answered_with_the_reply()
    {
        await using var harness = new InProcessHarness();
        await using var fx = new FrontFixture(
            null,
            builder =>
            {
                builder.Services.RemoveAll<HarnessClient>();
                builder.Services.AddSingleton(harness.Client());
            });
        harness.Model.Reply = "Four.";

        var answer = await fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience))
            .PostAsync("/turn", RelayTests.Json("""{"prompt":"2+2?"}"""));

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await answer.Content.ReadFromJsonAsync(FrontJsonContext.Default.TurnAnswerBody))!.Text.Should().Be("Four.");
    }
}
