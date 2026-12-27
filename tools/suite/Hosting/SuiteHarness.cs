using System.Net.Http.Json;


using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Harness;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Hosting;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Assistant.Suite.Hosting;

/// <summary>Where the in-process harness finds its model and its agent.</summary>
/// <param name="Agent">The agent's id: what its conversations are filed under.</param>
/// <param name="McpUrl">The agent's MCP endpoint, the world server's <c>/mcp</c>.</param>
/// <param name="HeaderSource">The address of the header source the agent's calls take their headers from.</param>
/// <param name="ModelEndpoint">The model server.</param>
/// <param name="ModelKey">The model server's key; never written anywhere but the harness's configuration in memory.</param>
/// <param name="Family">The model family the server runs.</param>
/// <param name="Variant">The variant of the family.</param>
/// <param name="WebSearchDirectory">The recordings a suite conversation's web searches are answered from.</param>
public sealed record HarnessSetup(
    string Agent, string McpUrl, string HeaderSource,
    string ModelEndpoint, string ModelKey, string Family, string Variant, string WebSearchDirectory)
{
    /// <summary>The embedding router, its model and the runner's key of it; null finds memory by words alone.</summary>
    public EmbeddingSetup? Embedding { get; init; }

    /// <summary>
    /// The tools the run switches, by name: the host's defaults of the operators' switches (<c>Harness:Tools:Defaults</c>).
    /// A tool not named here stands at the harness's own default, or the one the environment sets.
    /// </summary>
    public IReadOnlyDictionary<string, bool> Tools { get; init; } = new Dictionary<string, bool>();
}

/// <summary>
/// The harness, built as its service builds it, on an in-process test server: its state in a directory of its own that
/// is deleted when it stops, its model the real model server, its one agent the world server, and the headers of its
/// calls the fake source's. Its routes are reached through <see cref="Client"/>, as the front reaches them.
/// </summary>
public sealed class SuiteHarness : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _root;
    private SuiteHarness(WebApplication app, string root, HarnessSetup setup, SuiteClock clock)
    {
        _app = app;
        _root = root;
        Setup = setup;
        Clock = clock;
    }

    public HarnessSetup Setup { get; }

    /// <summary>What the harness takes for now.</summary>
    public SuiteClock Clock { get; }

    /// <summary>Builds and starts the harness; its definition of the agent is read in the background.</summary>
    public static async Task<SuiteHarness> StartAsync(HarnessSetup setup, CancellationToken cancellationToken)
    {
        var root = Path.Combine(Path.GetTempPath(), "tks-assistant-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var agent = $"Assistant:Agents:{setup.Agent}";
        var settings = new Dictionary<string, string?>
        {
            ["Conversation:DatabasePath"] = Path.Combine(root, "state.db"),
            ["Assistant:DefinitionRetry"] = "00:00:02",
            [$"{agent}:Name"] = setup.Agent,
            [$"{agent}:Url"] = setup.McpUrl,
            [$"{agent}:HeaderSource"] = setup.HeaderSource,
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
        foreach (var (tool, on) in setup.Tools)
            settings[$"Harness:Tools:Defaults:{tool}"] = on ? "true" : "false";

        // The settings are the host's command line, read before it chooses its services: the embedding model is one
        // the host registers only when it is configured.
        var arguments = settings.Where(s => s.Value is not null).Select(s => $"--{s.Key}={s.Value}").ToArray();
        var clock = new SuiteClock();
        var app = HarnessHost.Build(arguments, builder =>
        {
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft", LogLevel.Error);
        });
        await app.StartAsync(cancellationToken);
        return new SuiteHarness(app, root, setup, clock);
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

    /// <summary>
    /// Whether the agent's model is offered <paramref name="tool"/>: a tool switched off is denied over every pattern, so it
    /// is neither listed nor reachable through <c>tool_search</c>.
    /// </summary>
    public bool Offers(string tool) => _app.Services.GetRequiredService<ToolSwitches>().IsOn(Setup.Agent, tool);

    /// <summary>A client of the harness's routes, as the front for the agent.</summary>
    public HttpClient Client()
    {
        var client = _app.GetTestClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Add(AgentScope.AgentHeader, Setup.Agent);
        return client;
    }

    /// <summary>The person's page: a surface of theirs, as the front opens one.</summary>
    internal async Task<AcpSurface> SurfaceAsync(string subject, string displayName, bool managesKnowledge, CancellationToken cancellationToken)
    {
        var sockets = _app.GetTestServer().CreateWebSocketClient();
        sockets.ConfigureRequest = request => request.Headers[AgentScope.AgentHeader] = Setup.Agent;
        var socket = new AcpSocket(await sockets.ConnectAsync(new Uri(_app.GetTestServer().BaseAddress, HarnessRoutes.Acp), cancellationToken));
        await socket.OpenAsync(new AcpOpening
        {
            Subject = subject, DisplayName = displayName, Surface = true, Source = TurnClient.AnswerSource, MayManageKnowledge = managesKnowledge,
        }, cancellationToken);
        var surface = new AcpSurface(new AcpClient(socket), () =>
        {
            socket.Dispose();
            return ValueTask.CompletedTask;
        });
        await surface.Client.HelloAsync("tks-assistant-suite", cancellationToken);
        return surface;
    }

    /// <summary>
    /// Starts the turn of a wake, or finds the one the harness's own driver started of it, by the message id both share; null when there
    /// is nothing left to tell.
    /// </summary>
    internal async Task<string?> WakeAsync(string subject, string conversationId, string messageId, string? inputId, CancellationToken cancellationToken)
    {
        var harness = _app.Services.GetRequiredService<LocalHarness>();
        while (true)
        {
            var started = await harness.StartTurnAsync(Setup.Agent, new TurnRequest
            {
                MessageId = messageId, ConversationId = conversationId, InputId = inputId,
                Person = new TurnPerson { Subject = subject, DisplayName = SuiteRun.DisplayName },
                // A turn that runs is found by its message id: the prompt only makes the request whole.
                Prompt = inputId is null ? "(wake)" : "",
            }, cancellationToken);
            if (started.Value is { Held: null } turn)
                return turn.TurnId;
            if (started.Refusal is { Error: HarnessErrors.NothingToTell })
                return null;
            // The driver took the input first: the turn it started answers to the message id.
            if (inputId is null)
                throw new InvalidOperationException($"The wake {messageId} started no turn: {started.Refusal?.Message ?? "the inbox held it"}");
            inputId = null;
        }
    }

    /// <summary>Whether the conversation holds a turn that answered <paramref name="messageId"/>, ended or running.</summary>
    public async Task<bool> AnsweredAsync(string subject, string conversationId, string messageId, CancellationToken cancellationToken)
    {
        var history = await _app.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync(Setup.Agent, subject, conversationId, DateTimeOffset.UtcNow, cancellationToken);
        return history.Value?.Entries.Any(e => e.Turn?.MessageId == messageId) == true;
    }

    /// <summary>What the conversation's latest turn was given: the message, or the text of the wake that started it.</summary>
    public async Task<string?> LatestPromptAsync(string subject, string conversationId, CancellationToken cancellationToken)
    {
        var history = await _app.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync(Setup.Agent, subject, conversationId, DateTimeOffset.UtcNow, cancellationToken);
        return history.Value?.Entries.LastOrDefault(e => e.Turn is not null)?.Turn?.Prompt;
    }

    /// <summary>
    /// Reads the pictures <paramref name="subject"/>'s memory holds and embeds its entries and what was said in their conversations, which
    /// the harness's sweeps do while the model is idle.
    /// </summary>
    public async Task ReadMemoryAsync(string subject, CancellationToken cancellationToken)
    {
        var harness = _app.Services.GetRequiredService<LocalHarness>();
        await harness.TurnsIdleAsync();
        foreach (var entry in (await harness.ListMemoriesAsync(Setup.Agent, subject, cancellationToken)).Value!.Memories.Where(m => !m.Read))
            if ((await harness.ReadMemoryAsync(Setup.Agent, subject, entry.Key, cancellationToken)).Refusal is { } refusal)
                throw new InvalidOperationException($"The kept entry '{entry.Summary}' could not be read: {refusal.Message}");
        await harness.EmbedMemoriesAsync(Setup.Agent, subject, 100, cancellationToken);
        await harness.IndexPastConversationsAsync(Setup.Agent, subject, 100, cancellationToken);
    }

    /// <summary>
    /// Ends what an earlier case of the same person's left standing: the monitors, which this one's reminder would name, and the
    /// conversations, which the search of past conversations would find.
    /// </summary>
    public async Task ClearAsync(string subject, CancellationToken cancellationToken)
    {
        await StopMonitorsAsync(subject, cancellationToken);
        var harness = _app.Services.GetRequiredService<LocalHarness>();
        await harness.TurnsIdleAsync();
        foreach (var conversation in (await harness.ListConversationsAsync(Setup.Agent, subject, true, cancellationToken)).Value!.Conversations)
            if (await harness.DeleteConversationAsync(Setup.Agent, subject, conversation.Id, cancellationToken) is { } refusal)
                throw new InvalidOperationException($"The conversation '{conversation.Id}' of an earlier case could not be deleted: {refusal.Message}");
    }

    private async Task StopMonitorsAsync(string subject, CancellationToken cancellationToken)
    {
        var book = _app.Services.GetRequiredService<TheKrystalShip.Harness.Monitors.MonitorBook>();
        foreach (var monitor in await book.OfPersonAsync(Setup.Agent, subject, cancellationToken))
            if (monitor.EndedAt is null)
                await book.StopAsync(Setup.Agent, subject, monitor.Id, "the case ended", cancellationToken);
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
        // The step's time passes after the turn before it, whose last frame is read a moment before the turn is over: followed work
        // is left alone while a turn runs.
        await _app.Services.GetRequiredService<LocalHarness>().TurnsIdleAsync();
        await _app.Services.GetRequiredService<TheKrystalShip.Harness.Assistant.MonitorDriver>().PassAsync(at, cancellationToken);
        var monitors = await _app.Services.GetRequiredService<TheKrystalShip.Harness.Monitors.MonitorBook>()
            .OfAsync(Setup.Agent, subject, conversationId, cancellationToken);
        var inbox = _app.Services.GetRequiredService<LocalHarness>().InboxOf(Setup.Agent, subject, conversationId).Inputs;
        var wakes = new List<(DateTimeOffset At, string MessageId, string? InputId)>();
        foreach (var monitor in monitors.Where(m => m.Source != MonitorSources.Work))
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

        // Followed work holds one wake for the conversation, whatever it is of; the harness's own driver may have started it already.
        foreach (var wake in (await _app.Services.GetRequiredService<TheKrystalShip.Llm.Interfaces.IMonitorStore>().ListAsync(Setup.Agent, subject, cancellationToken))
            .Where(m => m.Source == MonitorSources.Work && m.ConversationId == conversationId).Select(m => m.WakeId).OfType<string>())
        {
            if (known.TryAdd(wake, 1))
                wakes.Add((at, wake, inbox.FirstOrDefault(i => i.MessageId == wake)?.InputId));
        }

        return [.. wakes.OrderBy(w => w.At).Select(w => (w.MessageId, w.InputId))];
    }

    /// <summary>
    /// The message id of the conversation's next turn that tells sub-agents' reports and is not <paramref name="followed"/>, as
    /// soon as the harness has started it; null once no sub-agent of the conversation works and every report is told.
    /// </summary>
    public async Task<string?> NextReportsAsync(
        string subject, string conversationId, IReadOnlySet<string> followed, CancellationToken cancellationToken)
    {
        var harness = _app.Services.GetRequiredService<LocalHarness>();
        var turns = _app.Services.GetRequiredService<TheKrystalShip.Harness.Turns.TurnManager>();
        var settled = false;
        while (true)
        {
            // Read in the order the work goes, so nothing moves past the read: what waits is taken by a turn, and a turn that
            // ends is recorded before it stops being open.
            var waits = harness.InboxOf(Setup.Agent, subject, conversationId).Inputs.Count > 0;
            var open = turns.OpenTurnsOf(Setup.Agent, subject);
            var history = (await harness.ReadConversationAsync(Setup.Agent, subject, conversationId, DateTimeOffset.UtcNow, cancellationToken)).Value;
            var telling = open.Where(t => t.Request.ConversationId == conversationId && t.Source?.Kind == InputSources.SubagentReport)
                .Select(t => t.Request.MessageId);
            var told = (history?.Entries ?? []).Where(e => e.Turn?.Source?.Kind == InputSources.SubagentReport).Select(e => e.Turn!.MessageId);
            if (told.Concat(telling).FirstOrDefault(id => id is not null && !followed.Contains(id)) is { } next)
                return next;

            var works = waits || open.Count > 0
                || (history?.Subagents ?? []).Any(s => s.State is SubagentStates.Working or SubagentStates.Waiting);
            if (!works && settled)
                return null;
            // A sub-agent's turn that has just ended is reported before its run is over: what is still after that is still.
            settled = !works;
            if (settled)
                await harness.TurnsIdleAsync().WaitAsync(cancellationToken);
            else
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    /// <summary>
    /// Writes <paramref name="knowledge"/> as documents of the agent's folder, labels and credit with them, adds each of
    /// <paramref name="directories"/> under its name as an operator adds one, and runs the
    /// runner's pass over the agent, which reads the folder and, when the harness has an embedding model, embeds the
    /// passages, so the first case finds them by meaning as a host's would.
    /// </summary>
    public async Task SeedKnowledgeAsync(
        IReadOnlyList<KnowledgeDocumentFile> knowledge, IReadOnlyDictionary<string, string> directories, CancellationToken cancellationToken)
    {
        var folder = _app.Services.GetRequiredService<AgentKnowledge>();
        foreach (var document in knowledge)
        {
            var written = await folder.PutDocumentAsync(Setup.Agent, document, createFolder: true, cancellationToken);
            if (written.Refusal is { } refusal)
                throw new InvalidOperationException($"The knowledge document {document.Name} was refused: {refusal.Message}");
        }

        foreach (var (name, path) in directories)
        {
            var added = await folder.AddDirectoryAsync(Setup.Agent, "suite", new KnowledgeDirectoryAdd { Path = path, Name = name }, cancellationToken);
            if (added.Refusal is { } refusal)
                throw new InvalidOperationException($"The directory {path} was refused as {name}: {refusal.Message}");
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
