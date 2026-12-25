using System.Globalization;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>
/// The harness in process, built as its service builds it and never started, so nothing runs beside what is measured: its store in a
/// directory of its own, one agent with the personal assistant's instructions, and the model server the environment names.
/// </summary>
internal sealed class Bench : IAsyncDisposable
{
    public const string Agent = "personal";

    private readonly WebApplication _app;
    private readonly string _root;

    private Bench(WebApplication app, string root, Recorder recorder)
    {
        _app = app;
        _root = root;
        Recorder = recorder;
    }

    public Recorder Recorder { get; }

    public RegisteredProfile Profile { get; private set; } = null!;

    public Scripted Model { get; private set; } = null!;

    public T Get<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    /// <summary>
    /// The harness over the model server of <c>Llm__Endpoint</c> with the key in the file <c>TKS_SUITE_MODEL_KEY_FILE</c> names, as the
    /// suites reach it. <paramref name="raw"/> is where every request and answer is kept, and <paramref name="settings"/> are settings of
    /// the harness beside the bench's own.
    /// </summary>
    public static Bench Open(TestSet set, int seed, string? raw, IEnumerable<string>? settings = null)
    {
        var root = Directory.CreateTempSubdirectory("tks-summary-check-").FullName;
        var key = Environment.GetEnvironmentVariable("TKS_SUITE_MODEL_KEY_FILE") is { Length: > 0 } file ? File.ReadAllText(file).Trim() : "";
        var recorder = new Recorder(raw);
        string[] arguments =
        [
            $"--Conversation:DatabasePath={Path.Combine(root, "state.db")}",
            $"--Llm:Endpoint={Environment.GetEnvironmentVariable("Llm__Endpoint") ?? "http://127.0.0.1:9"}",
            $"--Llm:LlamaCpp:ApiKey={key}",
            "--Llm:Provider=LlamaCpp", "--Llm:Family=gemma4", "--Llm:Variant=12b", $"--Llm:Seed={seed}",
            // The search is on offer as it is live, and no search is made: the bench answers every call itself.
            "--WebSearch:Providers:0:Kind=tavily", "--WebSearch:Providers:0:ApiKey=none", "--WebSearch:Providers:0:Endpoint=http://127.0.0.1:9/",
            "--Speech:Enabled=false", "--Images:Enabled=false",
            .. settings ?? [],
        ];
        var app = HarnessHost.Build(arguments, builder =>
        {
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.Replace(ServiceDescriptor.Singleton<ILlmClient>(sp => new Scripted(new LlamaCppLlmClient(
                sp.GetRequiredService<IOptions<LlmBackendOptions>>(), sp.GetRequiredService<IOptions<LlamaCppOptions>>(),
                sp.GetRequiredService<ILogger<LlamaCppLlmClient>>(), sp.GetRequiredService<ILlmContextWindow>(),
                sp.GetRequiredService<ModelProfileSource>(), recorder))));
        });
        var bench = new Bench(app, root, recorder) { Model = (Scripted)app.Services.GetRequiredService<ILlmClient>() };
        var registered = bench.Get<ProfileRegistry>().Register(Agent, new PluginProfile { Id = Agent, Version = "1", PromptAppendix = set.Instructions });
        bench.Profile = registered.Profile ?? throw new InvalidOperationException(string.Join("; ", registered.Problems));
        return bench;
    }

    /// <summary>The reminder that stands under a message, as the harness writes it when nothing saved bears on it.</summary>
    public static string Reminder(DateTimeOffset at) => string.Create(CultureInfo.InvariantCulture,
        $"<system-reminder>\nThe current time is {at:yyyy-MM-dd HH:mm zzz} ({at:dddd}).\n</system-reminder>");

    /// <summary>
    /// Writes the conversation's turns into the store as the turns they were, under its own id: all of them, or those after the first
    /// <paramref name="after"/> up to <paramref name="upTo"/>.
    /// </summary>
    public async Task WriteAsync(Conversation conversation, int after = 0, int upTo = int.MaxValue)
    {
        var store = Get<IConversationStore>();
        var calls = conversation.Turns.Take(after).Sum(t => t.Calls.Count);
        foreach (var turn in conversation.Turns.Skip(after).Take(upTo - after))
        {
            await store.AppendTurnAsync(Agent, new ConversationTurnRecord
            {
                ConversationId = conversation.Id,
                StartedAt = turn.At,
                CompletedAt = turn.At + TimeSpan.FromSeconds(8),
                UserPrompt = turn.Said,
                Reminder = Reminder(turn.At),
                SystemPromptHash = Profile.Hash,
                Tools = [.. turn.Calls.Select((c, round) => new RecordedToolCall(
                    new Tool(c.Tool), ToolArguments.Parse(c.Arguments), c.Result, 400, CallId: $"tc_{calls++}", Round: round))],
                Iterations = turn.Calls.Count + 1,
                Outcome = TurnOutcome.Ok,
                Think = false,
                Final = turn.Reply,
            });
        }
    }

    /// <summary>
    /// How many tokens a fold is told to keep so that it keeps <paramref name="turns"/>, the newest there are, and no other, by the
    /// estimate the compactor itself makes of a turn.
    /// </summary>
    public int TailTokens(IEnumerable<Turn> turns) =>
        turns.Sum(t =>
        {
            var messages = new List<LlmMessage> { LlmMessage.User($"{t.Said}\n\n{Reminder(t.At)}") };
            foreach (var call in t.Calls)
            {
                messages.Add(LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool(call.Tool), ToolArguments.Parse(call.Arguments), "tc_10")]));
                messages.Add(LlmMessage.Tool(new Tool(call.Tool), call.Result, "tc_10"));
            }

            messages.Add(LlmMessage.Assistant(t.Reply));
            return Get<TokenCalibration>().Tokens(Profile.Family, messages.Sum(TokenCalibration.Characters));
        }) + 20;

    /// <summary>The person's next message in the conversation, asked as a turn that leaves nothing in it.</summary>
    public AgentTurn Asking(Conversation conversation, string ask) => new()
    {
        Plugin = Agent,
        ConversationId = conversation.Id,
        UserPrompt = ask,
        Reminder = Reminder(conversation.Turns[^1].At + TimeSpan.FromMinutes(10)),
        SystemPrompt = Profile.Prompt.SystemPrompt,
        Tools = Profile.Prompt.Tools,
        PromptFamily = Profile.Family,
        Dispatcher = new NothingElse(),
        TodoGate = false,
        Steps = 6,
        Ephemeral = true,
    };

    /// <summary>The conversation as the model reads it, with nothing of a new turn in it.</summary>
    public Task<AgentRequestView> HeldAsync(Conversation conversation) => Get<ILlmAgent>().PreviewAsync(Asking(conversation, ""));

    /// <summary>
    /// Has the server read the conversation as its last turn did, up to the reply, so that it holds what it holds when a turn has
    /// just ended.
    /// </summary>
    public async Task HoldAsync(AgentRequestView held)
    {
        var read = await Get<IBackendScheduler>().ChatAsync(
            Profile.Family, [.. held.Messages.Take(held.Messages.Count - 1)], held.Tools,
            new LlmRequestOptions { Think = false, MaxTokens = 1 }, CancellationToken.None);
        if (read.IsFailure)
            throw new InvalidOperationException(read.Error);
    }

    /// <summary>What the assistant answers to the next message, and the tools it called on the way.</summary>
    public Task<(string Answer, IReadOnlyList<string> Calls)> AskAsync(Conversation conversation, string ask) => RunAsync(Asking(conversation, ask));

    /// <summary>What a turn answers, and the tools it called on the way.</summary>
    public async Task<(string Answer, IReadOnlyList<string> Calls)> RunAsync(AgentTurn turn)
    {
        var calls = new List<string>();
        await foreach (var happened in Get<ILlmAgent>().RunStreamAsync(turn))
        {
            switch (happened.Kind)
            {
                case AgentEventKind.ToolStart:
                    calls.Add($"{happened.ToolName} {(happened.ToolArguments is { } given ? ToolArguments.Raw(given) : "")}");
                    break;
                case AgentEventKind.Final:
                    // A question put to the person is what they read in place of a reply.
                    return (happened.Text is { Length: > 0 } text ? text : calls.LastOrDefault(c => c.StartsWith("question ", StringComparison.Ordinal)) ?? "", calls);
                case AgentEventKind.Error:
                    throw new InvalidOperationException($"{turn.ConversationId}: {happened.ErrorMessage}");
            }
        }

        throw new InvalidOperationException($"{turn.ConversationId}: the turn ended without a reply.");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Every tool finds nothing, so an answer comes from the conversation alone. The results of the conversation's own calls stay open to
    /// <c>read</c>, which the loop answers itself.
    /// </summary>
    private sealed class NothingElse : IToolDispatcher
    {
        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(call.Name.Name switch
            {
                BaseTools.Question => new ToolOutput("The questions are with the person.", EndsTurn: true),
                BaseTools.Recall => new ToolOutput($"Nothing saved holds \"{call.Arg("query")}\"."),
                BaseTools.Remember => new ToolOutput("Saved."),
                BaseTools.WebSearch => new ToolOutput($"<search_results query=\"{call.Arg("query")}\">\nNo results.\n</search_results>"),
                _ => ToolOutput.Failure("nothing found."),
            });
    }
}
