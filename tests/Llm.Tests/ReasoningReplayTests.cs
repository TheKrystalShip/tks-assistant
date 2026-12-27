using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Infrastructure;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Reasoning replay within a turn: the dialect value resolves like the others and a host's configuration selects it,
/// the llama.cpp builder sends each tool round's reasoning as <c>reasoning_content</c> only where the template renders
/// it, the agent loop keeps it for the rest of the turn and nowhere else, and the recorded render of Gemma 4's template
/// (<c>wire/reasoning-replay-gemma4-*.json</c>) shows it as the reasoning channel.
/// </summary>
public class ReasoningReplayTests
{
    private static readonly LlmBackendOptions Backend = new() { Model = "gemma4:12b" };

    private static readonly IReadOnlyList<LlmToolDefinition> Tools =
    [
        LlmToolDefinition.FromSchema(new Tool("server_status"), "Current state of a game server.",
            """{"type":"object","properties":{"server":{"type":"string"}},"required":["server"]}"""),
        LlmToolDefinition.FromSchema(new Tool("server_control"), "Starts or stops a game server.",
            """{"type":"object","properties":{"server":{"type":"string"},"verb":{"type":"string","enum":["start","stop"]}},"required":["server","verb"]}"""),
    ];

    private static LlmToolCall Call(string tool, string id, params (string Name, string? Value)[] arguments) =>
        new(new Tool(tool), ToolArguments.Of(arguments), id);

    /// <summary>
    /// An earlier turn with a tool round, then the turn running: two tool rounds after the person's last message. Every
    /// tool round carries reasoning, and so does the earlier turn's reply, which calls no tool.
    /// </summary>
    private static readonly IReadOnlyList<LlmMessage> Conversation =
    [
        LlmMessage.System("You are the assistant."),
        LlmMessage.User("is Ketchup up?"),
        LlmMessage.AssistantToolCalls([Call("server_status", "tc_1", ("server", "Ketchup"))]) with { Reasoning = "Check Ketchup's status." },
        LlmMessage.Tool(new Tool("server_status"), "Ketchup is stopped.", "tc_1"),
        LlmMessage.Assistant("Ketchup is stopped.") with { Reasoning = "Report it." },
        LlmMessage.User("start it"),
        LlmMessage.AssistantToolCalls([Call("server_control", "tc_2", ("server", "Ketchup"), ("verb", "start"))]) with
        {
            Reasoning = "The person wants Ketchup started.",
        },
        LlmMessage.Tool(new Tool("server_control"), "Ketchup is starting.", "tc_2"),
        LlmMessage.AssistantToolCalls([Call("server_status", "tc_3", ("server", "Ketchup"))]) with
        {
            Reasoning = "Confirm it came up.",
        },
        LlmMessage.Tool(new Tool("server_status"), "Ketchup is running.", "tc_3"),
    ];

    private static ModelProfileSource Replaying(string family = "gemma4", string variant = "12b") =>
        ModelProfileSource.Of(ModelProfileResolver.Resolve(family, variant,
            new ModelProfileSettings { LlamaCpp = new DialectSettings { ReasoningReplay = ReasoningReplay.ReasoningContent } }));

    private static LlamaCppChatRequest Build(IReadOnlyList<LlmMessage> messages, ModelProfileSource model, bool think) =>
        LlamaCppRequestBuilder.Build(Backend, new LlamaCppOptions(), messages, Tools, stream: false, new LlmRequestOptions { Think = think }, model);

    private static List<string?> Sent(LlamaCppChatRequest request) => [.. request.Messages.Select(m => m.ReasoningContent)];

    private static string Recorded(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wire", name)).Trim();

    // ---- the dialect value ------------------------------------------------------------------

    [Theory]
    [InlineData("gemma4", "12b", ReasoningReplay.ReasoningContent)]
    [InlineData("gemma4", "e2b", ReasoningReplay.ReasoningContent)]
    [InlineData("qwen3.5", "9b", ReasoningReplay.None)]
    [InlineData(null, null, ReasoningReplay.None)]
    public void A_family_whose_publisher_keeps_thoughts_between_tool_calls_replays_them_on_llama_cpp(
        string? family, string? variant, ReasoningReplay expected)
    {
        var profile = ModelProfileResolver.Resolve(family, variant, null).Profile;

        profile.LlamaCpp.ReasoningReplay.Should().Be(expected);
        profile.Ollama.ReasoningReplay.Should().Be(ReasoningReplay.None);
        profile.LiteRtLm.ReasoningReplay.Should().Be(ReasoningReplay.None);
    }

    [Fact]
    public void The_hosts_configuration_selects_reasoning_content_on_llama_cpp()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Provider"] = "LlamaCpp",
            ["Llm:Endpoint"] = "http://127.0.0.1:1",
            ["Llm:Family"] = "qwen3.5",
            ["Llm:Variant"] = "9b",
            ["Llm:Profile:LlamaCpp:ReasoningReplay"] = "ReasoningContent",
            ["Conversation:DatabasePath"] = Path.Combine(Path.GetTempPath(), "never-opened.db"),
        }).Build();

        using var services = new ServiceCollection().AddLogging().AddLocalLlm(configuration).BuildServiceProvider();

        var model = services.GetRequiredService<ModelProfileSource>();
        model.Dialect.ReasoningReplay.Should().Be(ReasoningReplay.ReasoningContent);
        model.Profile.Ollama.ReasoningReplay.Should().Be(ReasoningReplay.None);
        model.Problems.Should().BeEmpty();
        services.GetRequiredService<ModelIdentity>().Report.NotInForce.Should().BeEmpty();
    }

    [Fact]
    public void A_backend_that_cannot_send_reasoning_reports_the_replay_not_in_force()
    {
        var model = ModelProfileSource.Of(ModelProfileResolver.Resolve("gemma4", "12b",
            new ModelProfileSettings { LiteRtLm = new DialectSettings { ReasoningReplay = ReasoningReplay.ReasoningContent } }), LlmProvider.LiteRtLm);

        new ModelIdentity(model, BackendMechanisms.None, new NoModelDetector(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ModelIdentity>.Instance)
            .Report.NotInForce.Should().ContainSingle().Which.Should().Contain("reasoning_content");
    }

    // ---- the llama.cpp builder --------------------------------------------------------------

    [Fact]
    public void Reasoning_goes_on_the_tool_rounds_after_the_persons_last_message_with_reasoning_on()
    {
        Sent(Build(Conversation, Replaying(), think: true)).Should().Equal(
            null, null, null, null, null, null, "The person wants Ketchup started.", null, "Confirm it came up.", null);
    }

    [Fact]
    public void What_is_known_of_the_person_joins_the_first_message_and_moves_no_reasoning()
    {
        IReadOnlyList<LlmMessage> messages = [Conversation[0], LlmMessage.System("<person>Cristian</person>"), .. Conversation.Skip(1)];

        Sent(Build(messages, Replaying(), think: true)).Should().Equal(
            null, null, null, null, null, null, "The person wants Ketchup started.", null, "Confirm it came up.", null);
    }

    [Fact]
    public void Nothing_is_sent_with_reasoning_off()
    {
        Sent(Build(Conversation, Replaying(), think: false)).Should().AllSatisfy(r => r.Should().BeNull());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("qwen3.5", "9b")]
    public void Nothing_is_sent_by_a_dialect_that_replays_none(string? family, string? variant)
    {
        var body = JsonSerializer.Serialize(
            Build(Conversation, ModelProfileSource.Declared(family, variant), think: true), LlmWireJsonContext.Default.LlamaCppChatRequest);

        body.Should().NotContain("reasoning_content");
    }

    [Fact]
    public void A_later_system_message_sent_as_a_reminder_is_the_persons_last_message()
    {
        IReadOnlyList<LlmMessage> messages = [.. Conversation.Take(8), LlmMessage.System("<person>Cristian</person>"), .. Conversation.Skip(8)];

        Sent(Build(messages, Replaying("qwen3.5", "9b"), think: true)).Should().Equal(
            null, null, null, null, null, null, null, null, null, "Confirm it came up.", null);
    }

    // ---- the recorded render ----------------------------------------------------------------

    /// <summary>
    /// The body the token counter sends <c>/apply-template</c> for <see cref="Conversation"/>, recorded with the answer
    /// the served Gemma 4 template gave for it: the builder still sends that body, and the template wrote each replayed
    /// reasoning as the reasoning channel that opens the round's call.
    /// </summary>
    [Fact]
    public void Gemma4s_template_renders_the_replayed_reasoning_as_its_reasoning_channel()
    {
        var built = Build(Conversation, Replaying(), think: true);
        var template = new LlamaCppTemplateRequest
        {
            Messages = built.Messages,
            Tools = built.Tools,
            ToolChoice = built.ToolChoice,
            ParallelToolCalls = built.ParallelToolCalls,
            ChatTemplateKwargs = built.ChatTemplateKwargs,
        };
        JsonSerializer.Serialize(template, LlmWireJsonContext.Default.LlamaCppTemplateRequest)
            .Should().Be(Recorded("reasoning-replay-gemma4-apply-template.json"));

        var rendered = JsonSerializer.Deserialize(
            Recorded("reasoning-replay-gemma4-rendered.json"), LlmWireJsonContext.Default.LlamaCppTemplateAnswer)!.Prompt;

        rendered.Should().Contain("<|channel>thought\nThe person wants Ketchup started.\n<channel|><|tool_call>call:server_control{");
        rendered.Should().Contain("<|channel>thought\nConfirm it came up.\n<channel|><|tool_call>call:server_status{");
        rendered.Should().NotContain("Check Ketchup's status.");
    }

    // ---- the agent loop ---------------------------------------------------------------------

    private const string ConversationId = "cli:reasoning";

    private static LlmStreamChunk[] Round(string reasoning, LlmToolCall call) =>
    [
        new(null, null, false, ThinkingDelta: reasoning),
        new(null, [call], false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Reply(string reasoning, string text) =>
    [
        new(null, null, false, ThinkingDelta: reasoning),
        new(text, null, false),
        new(null, null, true),
    ];

    private static AgentTurn Turn(string prompt) => new()
    {
        Plugin = "tests",
        ConversationId = ConversationId,
        UserPrompt = prompt,
        SystemPrompt = "system",
        Tools = Tools,
        Think = true,
    };

    private static async Task DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    [Fact]
    public async Task The_loop_keeps_each_rounds_reasoning_for_the_rest_of_its_turn_and_never_beyond()
    {
        var client = new ScriptedClient(
            Round("The person wants Ketchup started.", LlmToolCall.Create(new Tool("server_control"), new Dictionary<string, string?> { ["server"] = "Ketchup", ["verb"] = "start" })),
            Round("Confirm it came up.", LlmToolCall.Create(new Tool("server_status"), new Dictionary<string, string?> { ["server"] = "Ketchup" })),
            Reply("Say it is running.", "Ketchup is running."),
            Reply("Answer the thanks.", "You're welcome."));
        var store = new TestConversationStore();
        var dispatcher = Substitute.For<IToolDispatcher>();
        dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("Done."));
        var agent = TestContext.RoomyAgent(TestScheduler.Over(client), dispatcher, store, Options.Create(new LlmAgentOptions()));

        await DrainAsync(agent.RunStreamAsync(Turn("start Ketchup")));

        client.Sent[0].Should().AllSatisfy(m => m.Reasoning.Should().BeNull());
        client.Sent[1].Where(m => m.ToolCalls is not null).Select(m => m.Reasoning)
            .Should().Equal("The person wants Ketchup started.");
        client.Sent[2].Where(m => m.ToolCalls is not null).Select(m => m.Reasoning)
            .Should().Equal("The person wants Ketchup started.", "Confirm it came up.");

        // The store holds the reasoning it holds of every turn, for the record and once: each round's on its step,
        // the reply's on the turn's end.
        store.Steps.Select(s => s.Thinking).Should().Equal("The person wants Ketchup started.", "Confirm it came up.");
        store.Turns.Should().ContainSingle().Which.Thinking.Should().Be("Say it is running.");

        await DrainAsync(agent.RunStreamAsync(Turn("thanks")));

        var next = client.Sent[3];
        next.SelectMany(m => m.ToolCalls ?? []).Should().HaveCount(2, "the earlier turn's calls are replayed");
        next.Should().AllSatisfy(m => m.Reasoning.Should().BeNull());
        Sent(Build(next, Replaying(), think: true)).Should().AllSatisfy(r => r.Should().BeNull());
    }

    private sealed class ScriptedClient(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<List<LlmMessage>> Sent { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
