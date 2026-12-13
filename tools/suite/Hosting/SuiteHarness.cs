using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Person;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Assistant.Suite.Hosting;

/// <summary>Where the in-process harness finds its model and its agent.</summary>
/// <param name="Agent">The agent's id: what its conversations are filed under.</param>
/// <param name="McpUrl">The agent's MCP endpoint, the world server's <c>/mcp</c>.</param>
/// <param name="Application">The agent's application at the identity provider.</param>
/// <param name="Audience">The audience of the agent's tokens.</param>
/// <param name="IdentityAddress">The fake identity provider's address.</param>
/// <param name="ModelEndpoint">The model server.</param>
/// <param name="ModelKey">The model server's key; never written anywhere but the harness's configuration in memory.</param>
/// <param name="Family">The model family the server runs.</param>
/// <param name="Variant">The variant of the family.</param>
/// <param name="WebSearchDirectory">The recordings a suite conversation's web searches are answered from.</param>
public sealed record HarnessSetup(
    string Agent, string McpUrl, string Application, string Audience, string IdentityAddress,
    string ModelEndpoint, string ModelKey, string Family, string Variant, string WebSearchDirectory)
{
    /// <summary>The embedding router, its model and the runner's key of it; null finds memory by words alone.</summary>
    public EmbeddingSetup? Embedding { get; init; }
}

/// <summary>
/// The harness, built as its service builds it, on an in-process test server: its state in a directory of its own that
/// is deleted when it stops, its model the real model server, its one agent the world server, and its identity provider
/// the fake one. Its routes are reached through <see cref="Client"/>, as the front reaches them.
/// </summary>
public sealed class SuiteHarness : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _root;
    private readonly string _key;

    private SuiteHarness(WebApplication app, string root, string key, HarnessSetup setup)
    {
        _app = app;
        _root = root;
        _key = key;
        Setup = setup;
    }

    public HarnessSetup Setup { get; }

    /// <summary>Builds and starts the harness; its definition of the agent is read in the background.</summary>
    public static async Task<SuiteHarness> StartAsync(HarnessSetup setup, CancellationToken cancellationToken)
    {
        var root = Path.Combine(Path.GetTempPath(), "tks-assistant-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var keys = Path.Combine(root, "front-keys");
        await File.WriteAllTextAsync(keys, $"suite {key}\n", cancellationToken);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keys, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var agent = $"Assistant:Agents:{setup.Agent}";
        var settings = new Dictionary<string, string?>
        {
            ["Harness:FrontKeysPath"] = keys,
            ["Conversation:DatabasePath"] = Path.Combine(root, "state.db"),
            ["Assistant:GrantsPath"] = Path.Combine(root, "grants.db"),
            ["Assistant:Auth:Address"] = setup.IdentityAddress,
            ["Assistant:Auth:ClientId"] = "assistant",
            ["Assistant:Auth:ClientSecret"] = "suite",
            ["Assistant:DefinitionRetry"] = "00:00:02",
            [$"{agent}:Name"] = setup.Agent,
            [$"{agent}:Url"] = setup.McpUrl,
            [$"{agent}:Audience"] = setup.Audience,
            [$"{agent}:Application"] = setup.Application,
            ["Llm:Provider"] = "LlamaCpp",
            ["Llm:Endpoint"] = setup.ModelEndpoint,
            ["Llm:LlamaCpp:ApiKey"] = setup.ModelKey,
            ["Llm:Family"] = setup.Family,
            ["Llm:Variant"] = setup.Variant,

            // A suite conversation's searches are answered from recordings: the key only puts the tool on offer, and the
            // provider's address leads nowhere.
            ["WebSearch:Providers:0:Kind"] = "tavily",
            ["WebSearch:Providers:0:ApiKey"] = "suite-recordings-only",
            ["WebSearch:Providers:0:Endpoint"] = "http://127.0.0.1:9/",
            ["WebSearch:ReplayPrefix"] = SuiteRun.ConversationPrefix,
            ["WebSearch:ReplayDirectory"] = setup.WebSearchDirectory,
            ["WebSearch:StatePath"] = Path.Combine(root, "web-search-calls"),

            ["Llm:Embedding:Endpoint"] = setup.Embedding?.Endpoint,
            ["Llm:Embedding:Model"] = setup.Embedding?.Model,
            ["Llm:Embedding:ApiKey"] = setup.Embedding?.Key,

            // No daemon of the host's is reached.
            ["Speech:Enabled"] = "false",
            ["Images:Enabled"] = "false",
        };

        // The settings are the host's command line, read before it chooses its services: the embedding model is one
        // the host registers only when it is configured.
        var arguments = settings.Where(s => s.Value is not null).Select(s => $"--{s.Key}={s.Value}").ToArray();
        var app = HarnessHost.Build(arguments, builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft", LogLevel.Error);
        });
        await app.StartAsync(cancellationToken);
        return new SuiteHarness(app, root, key, setup);
    }

    /// <summary>
    /// The model profile the harness resolved, as the report names it: the family and variant, and the dialect values a
    /// host may set (<c>Llm__Profile__…</c> in the environment reaches the harness as it reaches the service).
    /// </summary>
    public string ProfileName
    {
        get
        {
            var model = _app.Services.GetRequiredService<TheKrystalShip.Llm.Profiles.ModelProfileSource>();
            return $"{model.Profile.Name} (schema projection {model.Dialect.SchemaProjection}, reasoning replay {model.Dialect.ReasoningReplay})";
        }
    }

    /// <summary>A client of the harness's routes, as the front for the agent.</summary>
    public HttpClient Client()
    {
        var client = _app.GetTestClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        client.DefaultRequestHeaders.Add(FrontAuthentication.AgentHeader, Setup.Agent);
        return client;
    }

    /// <summary>What the conversation's latest turn was given: the message, or the text of the wake that started it.</summary>
    public async Task<string?> LatestPromptAsync(string subject, string conversationId, CancellationToken cancellationToken)
    {
        var history = await _app.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync(Setup.Agent, subject, conversationId, DateTimeOffset.UtcNow, cancellationToken);
        return history.Value?.Entries.LastOrDefault(e => e.Turn is not null)?.Turn?.Prompt;
    }

    /// <summary>
    /// Runs the monitors once as of <paramref name="at"/>, their polls called on the world server as the person, and answers
    /// the wakes that round put in <paramref name="conversationId"/>'s inbox, oldest first: each by the message id that
    /// starts its turn, with the input that holds it while it waits there. <paramref name="known"/> counts the wakes of each
    /// monitor already answered, and is brought up to date.
    /// </summary>
    public async Task<IReadOnlyList<(string MessageId, string? InputId)>> RunMonitorsAsync(
        string subject, string conversationId, DateTimeOffset at, Dictionary<string, int> known, CancellationToken cancellationToken)
    {
        await _app.Services.GetRequiredService<TheKrystalShip.Harness.Assistant.MonitorDriver>().PassAsync(at, cancellationToken);
        var monitors = await _app.Services.GetRequiredService<TheKrystalShip.Harness.Monitors.MonitorBook>()
            .OfAsync(Setup.Agent, subject, conversationId, cancellationToken);
        var inbox = _app.Services.GetRequiredService<LocalHarness>().InboxOf(Setup.Agent, subject, conversationId).Inputs;
        var wakes = new List<(DateTimeOffset At, string MessageId, string? InputId)>();
        foreach (var monitor in monitors)
        {
            var held = monitor.Runs.Count(r => r.Outcome is MonitorOutcomes.Woke or MonitorOutcomes.Expired);
            var answered = known.GetValueOrDefault(monitor.Id);
            var times = monitor.Runs.Where(r => r.Outcome is MonitorOutcomes.Woke or MonitorOutcomes.Expired).Select(r => r.At).ToList();
            for (var n = answered + 1; n <= held; n++)
            {
                var id = TheKrystalShip.Harness.Monitors.MonitorBook.WakeMessageId(monitor.Id, n);
                wakes.Add((times.ElementAtOrDefault(n - 1 - (held - times.Count)), id, inbox.FirstOrDefault(i => i.MessageId == id)?.InputId));
            }

            known[monitor.Id] = held;
        }

        return [.. wakes.OrderBy(w => w.At).Select(w => (w.MessageId, w.InputId))];
    }

    /// <summary>
    /// Writes <paramref name="knowledge"/> as documents of the agent's folder, labels and credit with them, and runs the
    /// runner's pass over the agent, which reads the folder and, when the harness has an embedding model, embeds the
    /// passages, so the first case finds them by meaning as a host's would.
    /// </summary>
    public async Task SeedKnowledgeAsync(IReadOnlyList<KnowledgeDocumentFile> knowledge, CancellationToken cancellationToken)
    {
        var folder = _app.Services.GetRequiredService<AgentKnowledge>();
        foreach (var document in knowledge)
        {
            var written = await folder.PutDocumentAsync(Setup.Agent, document, createFolder: true, cancellationToken);
            if (written.Refusal is { } refusal)
                throw new InvalidOperationException($"The knowledge document {document.Name} was refused: {refusal.Message}");
        }

        if (Setup.Embedding is null)
            return;
        if (_app.Services.GetRequiredService<ITextEmbedder>().Model is null)
            throw new InvalidOperationException("The harness was given an embedding model and holds none.");
        await _app.Services.GetRequiredService<LocalHarness>().KnowledgePassAsync(Setup.Agent, 0, null, cancellationToken);
        var waiting = _app.Services.GetRequiredService<TheKrystalShip.Embedding.EmbeddingEngine>().WaitingForVector;
        if (waiting > 0)
            throw new InvalidOperationException($"{waiting} passages of the knowledge could not be embedded: the embedding server did not answer.");
    }

    /// <summary>Waits until the harness has read the agent's definition; answers why it could not when it gives up.</summary>
    public async Task<string?> DefinitionReadAsync(TimeSpan patience, CancellationToken cancellationToken)
    {
        using var client = Client();
        var until = DateTimeOffset.UtcNow + patience;
        string? problem = null;
        while (DateTimeOffset.UtcNow < until)
        {
            var agents = await client.GetFromJsonAsync("/agents", SuiteJsonContext.Default.AgentsData, cancellationToken);
            var agent = agents?.Agents.FirstOrDefault(a => a.Id == Setup.Agent);
            if (agent?.ProfileHash is { Length: > 0 })
                return null;
            problem = agent?.Problem;
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        return problem ?? "the harness read no definition of the agent";
    }

    /// <summary>Starts, or renews, the person's grant with their token.</summary>
    public async Task StartGrantAsync(string subject, string token, CancellationToken cancellationToken)
    {
        using var client = Client();
        using var response = await client.PutAsync(
            "/grants/" + Uri.EscapeDataString(subject),
            JsonContent.Create(new GrantStart { Token = token }, AgentContractsJsonContext.Default.GrantStart),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"The harness did not start the grant of {subject}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken)}");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
