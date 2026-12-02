using System.Text;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Tests.Tokenizers;
using TheKrystalShip.Llm.Tokenizers;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The on-device token counter against a fake engine: a chat template that writes each message between turn markers, the
/// tools inside the system turn and, after a message that is not a tool result, the prompt that invites the reply, and the
/// bundled fixture tokenizer. What the counter is held to is the text the fake renders, counted by that tokenizer.
/// </summary>
public sealed class LiteRtLmTokenCounterTests
{
    internal const string ModelFile = "/models/fake.litertlm";

    private static readonly SentencePieceEncoder Encoder = LoadEncoder();

    private static readonly LlmToolDefinition Timer = LlmToolDefinition.Create(
        new Tool("set_timer"), "Sets a timer for a number of minutes.", new LlmToolParameter("minutes", "How long.", Type: "integer"));

    private static readonly LlmToolDefinition Torch = LlmToolDefinition.Create(new Tool("set_flashlight"), "Turns the light on or off.");

    private static SentencePieceEncoder LoadEncoder()
    {
        var loaded = SentencePieceEncoder.Load(TokenizerFixtures.Model("bpe"));
        loaded.Succeeded.Should().BeTrue(loaded.Reason);
        return loaded.Encoder!;
    }

    private static LiteRtLmTokenCounter CounterOver(FakeEngine engine) =>
        new(engine, NullLogger<LiteRtLmTokenCounter>.Instance, _ => SentencePieceEncoder.Load(TokenizerFixtures.Model("bpe")));

    private static int Expected(string rendered) => Encoder.StartTokens + Encoder.Count(rendered);

    private static List<LlmMessage> Conversation() =>
    [
        LlmMessage.System("You are an assistant on a phone."),
        LlmMessage.User("What is the weather in Madrid?"),
        new(LlmRole.Assistant, "") { ToolCalls = [new LlmToolCall(new Tool("set_timer"), ToolArguments.Parse("""{"minutes":3}"""))] },
        new(LlmRole.Tool, "It is sunny.") { ToolName = new Tool("set_timer") },
        new(LlmRole.Tool, "And warm.") { ToolName = new Tool("set_flashlight") },
        LlmMessage.Assistant("Sunny and warm."),
        LlmMessage.User("Thank you very much."),
    ];

    [Fact]
    public async Task The_total_is_the_start_tokens_and_the_tokens_of_the_text_the_engine_renders()
    {
        var engine = new FakeEngine();
        var messages = Conversation();

        var count = await CounterOver(engine).CountAsync(new TokenCountRequest(messages, [Timer, Torch]));

        count!.Total.Should().Be(Expected(FakeEngine.Template(messages, [Timer, Torch])));
        count.Messages.Should().BeEmpty("a count that is not itemized gives the total alone");
        engine.Renders.Should().HaveCount(1, "the whole prompt is one render");
    }

    [Fact]
    public async Task The_engine_is_asked_for_the_conversation_the_request_opens_and_the_last_message_sent_to_it()
    {
        var engine = new FakeEngine();

        await CounterOver(engine).CountAsync(new TokenCountRequest(Conversation(), [Timer]));

        var asked = engine.Renders.Single();
        asked.Conversation.SystemInstruction.Should().Be("You are an assistant on a phone.");
        asked.Conversation.Tools.Select(t => t.Name).Should().Equal("set_timer");
        asked.Conversation.Messages.Select(m => m.Role).Should().Equal("user", "model", "tool", "model");
        asked.Last!.Role.Should().Be("user");
        asked.Last.Text.Should().Be("Thank you very much.");
    }

    [Fact]
    public async Task Results_that_answer_one_message_of_calls_are_one_message_to_the_engine()
    {
        var engine = new FakeEngine();

        await CounterOver(engine).CountAsync(new TokenCountRequest(Conversation()[..5], null));

        var asked = engine.Renders.Single();
        asked.Last!.Role.Should().Be("tool");
        asked.Last.ToolResponses!.Select(r => r.Name).Should().Equal("set_timer", "set_flashlight");
    }

    [Fact]
    public async Task A_request_of_a_system_message_alone_is_the_conversation_opening()
    {
        var engine = new FakeEngine();

        var count = await CounterOver(engine).CountAsync(new TokenCountRequest([LlmMessage.System("Be brief.")], [Torch]));

        engine.Renders.Single().Last.Should().BeNull();
        count!.Total.Should().Be(Expected(FakeEngine.Template([LlmMessage.System("Be brief.")], [Torch])));
    }

    [Fact]
    public async Task The_parts_of_an_itemized_count_add_up_to_the_total()
    {
        var messages = Conversation();
        var count = await CounterOver(new FakeEngine()).CountAsync(new TokenCountRequest(messages, [Timer, Torch], Itemized: true));

        count!.Messages.Should().HaveCount(messages.Count);
        count.Tools.Should().HaveCount(2);
        (count.Messages.Sum() + count.Tools.Sum()).Should().Be(count.Total);
        count.Total.Should().Be(Expected(FakeEngine.Template(messages, [Timer, Torch])));
    }

    [Fact]
    public async Task A_message_is_the_difference_of_two_neighbouring_prefixes_and_the_first_carries_the_wrapping()
    {
        var messages = Conversation();
        var count = (await CounterOver(new FakeEngine()).CountAsync(new TokenCountRequest(messages, null, Itemized: true)))!;

        var prefixes = Enumerable.Range(1, messages.Count).Select(n => Expected(FakeEngine.Template(messages[..n], []))).ToList();
        count.Messages[0].Should().Be(prefixes[0], "the first message's prefix holds the start tokens and the wrapping of the prompt");
        for (var i = 1; i < messages.Count; i++)
            count.Messages[i].Should().Be(prefixes[i] - prefixes[i - 1], "message {0}", i);
    }

    [Fact]
    public async Task A_tool_is_the_instruction_rendered_with_it_less_without_it()
    {
        var count = (await CounterOver(new FakeEngine()).CountAsync(
            new TokenCountRequest([LlmMessage.System("S"), LlmMessage.User("Hi")], [Timer, Torch], Itemized: true)))!;

        var none = Expected(FakeEngine.Template([LlmMessage.System("S")], []));
        var one = Expected(FakeEngine.Template([LlmMessage.System("S")], [Timer]));
        var both = Expected(FakeEngine.Template([LlmMessage.System("S")], [Timer, Torch]));
        count.Tools.Should().Equal(one - none, both - one);
        count.Tools.Should().OnlyContain(t => t > 0);
    }

    [Fact]
    public async Task Several_leading_system_messages_are_each_a_prefix_of_the_instruction()
    {
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("Base prompt."), LlmMessage.System("Remember the person's name."), LlmMessage.User("Hello there."),
        };

        var count = (await CounterOver(new FakeEngine()).CountAsync(new TokenCountRequest(messages, null, Itemized: true)))!;

        var first = Expected(FakeEngine.Template([messages[0]], []));
        var both = Expected(FakeEngine.Template([LlmMessage.System("Base prompt.\n\nRemember the person's name.")], []));
        count.Messages[0].Should().Be(first);
        count.Messages[1].Should().Be(both - first);
        (count.Messages.Sum()).Should().Be(count.Total);
    }

    [Fact]
    public async Task A_message_the_engine_is_never_sent_adds_nothing()
    {
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("S"), LlmMessage.User("Hi"), LlmMessage.Assistant(""), LlmMessage.User("Again"),
        };

        var count = (await CounterOver(new FakeEngine()).CountAsync(new TokenCountRequest(messages, null, Itemized: true)))!;

        count.Messages[2].Should().Be(0);
        count.Messages.Sum().Should().Be(count.Total);
        count.Total.Should().Be(Expected(FakeEngine.Template([messages[0], messages[1], messages[3]], [])));
    }

    [Fact]
    public async Task The_system_prefixes_count_the_content_cut_at_each_offset_without_the_wrapping()
    {
        var system = "First part. Second part. Third part.";
        var messages = new List<LlmMessage> { LlmMessage.System(system), LlmMessage.User("Hi") };

        var count = (await CounterOver(new FakeEngine()).CountAsync(
            new TokenCountRequest(messages, null, Itemized: true, SystemPrefixes: [11, 24])))!;

        var empty = Expected(FakeEngine.Template([LlmMessage.System("")], []));
        count.SystemPrefixes.Should().Equal(
            Expected(FakeEngine.Template([LlmMessage.System(system[..11])], [])) - empty,
            Expected(FakeEngine.Template([LlmMessage.System(system[..24])], [])) - empty);
        count.SystemPrefixes[0].Should().BeLessThan(count.SystemPrefixes[1]);
    }

    [Fact]
    public async Task A_conversation_that_grows_costs_what_is_new_and_a_replay_costs_nothing()
    {
        var engine = new FakeEngine();
        var counter = CounterOver(engine);
        var messages = Conversation();

        await counter.CountAsync(new TokenCountRequest(messages[..4], null, Itemized: true));
        var first = engine.Renders.Count;
        await counter.CountAsync(new TokenCountRequest(messages[..4], null, Itemized: true));
        engine.Renders.Count.Should().Be(first, "the same request is held");

        await counter.CountAsync(new TokenCountRequest(messages[..5], null, Itemized: true));
        engine.Renders.Count.Should().Be(first + 1, "one more message is one more prefix, and its total is that prefix");
    }

    [Fact]
    public async Task What_the_engine_reads_with_is_part_of_what_a_count_is_held_under()
    {
        var engine = new FakeEngine();
        var counter = CounterOver(engine);
        var request = new TokenCountRequest(Conversation(), null);

        await counter.CountAsync(request);
        engine.Fingerprint = "reasoning";
        await counter.CountAsync(request);

        engine.Renders.Should().HaveCount(2);
    }

    [Fact]
    public async Task Pictures_are_left_out_of_what_is_rendered()
    {
        var engine = new FakeEngine();
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("S"),
            LlmMessage.User("What is this?") with { Images = [new LlmImage("image/png", [1, 2, 3])] },
        };

        await CounterOver(engine).CountAsync(new TokenCountRequest(messages, null));

        engine.Renders.Single().Last!.Images.Should().BeNull();
    }

    [Fact]
    public async Task A_tokenizer_that_cannot_be_counted_exactly_makes_the_count_unavailable()
    {
        var engine = new FakeEngine();
        var counter = new LiteRtLmTokenCounter(
            engine, NullLogger<LiteRtLmTokenCounter>.Instance,
            _ => SentencePieceEncoder.Load(TokenizerBytes.SmallModel(modelType: 1)));

        var count = await counter.CountAsync(new TokenCountRequest(Conversation(), null));

        count.Should().BeNull();
        engine.Renders.Should().BeEmpty("nothing is rendered that cannot be counted");
    }

    [Fact]
    public async Task An_engine_that_names_no_model_file_gives_no_count()
    {
        var engine = new FakeEngine { ModelFile = null };

        (await CounterOver(engine).CountAsync(new TokenCountRequest(Conversation(), null))).Should().BeNull();
    }

    [Fact]
    public async Task An_engine_that_cannot_render_gives_no_count_and_counts_again_once_it_can()
    {
        var engine = new FakeEngine { Refuses = true };
        var counter = CounterOver(engine);
        var request = new TokenCountRequest(Conversation(), null);

        (await counter.CountAsync(request)).Should().BeNull();
        engine.Refuses = false;

        (await counter.CountAsync(request)).Should().NotBeNull("a failed render is not held");
    }

    [Fact]
    public async Task Parts_that_do_not_add_up_to_the_rendered_prompt_make_the_count_unavailable()
    {
        // A template that writes the tools after the history rather than in the system turn.
        var engine = new FakeEngine { ToolsAfterHistory = true };

        var count = await CounterOver(engine).CountAsync(new TokenCountRequest(Conversation(), [Timer, Torch], Itemized: true));

        count.Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_count_throws_rather_than_answering_unavailable()
    {
        using var cancelled = new CancellationTokenSource();
        var engine = new FakeEngine { Stalled = new TaskCompletionSource() };

        var counting = CounterOver(engine).CountAsync(new TokenCountRequest(Conversation(), null), cancelled.Token);
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancelled.CancelAsync();

        await counting.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void The_provider_registers_the_counter()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Provider"] = "LiteRtLm",
            ["Llm:ContextWindow"] = "8192",
            ["Conversation:DatabasePath"] = Path.Combine(Path.GetTempPath(), "never-opened.db"),
        }).Build();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILiteRtLmEngine>(new FakeEngine())
            .AddLocalLlm(configuration)
            .BuildServiceProvider();

        services.GetRequiredService<ILlmTokenCounter>().Should().BeOfType<LiteRtLmTokenCounter>();
    }

    /// <summary>An engine that renders with a fake template and records what it was asked.</summary>
    private sealed class FakeEngine : ILiteRtLmEngine
    {
        public List<LiteRtLmRenderRequest> Renders { get; } = [];

        public string? ModelFile { get; set; } = LiteRtLmTokenCounterTests.ModelFile;

        public string Fingerprint { get; set; } = "plain";

        public bool Refuses { get; set; }

        /// <summary>When set, a render waits on it until it is cancelled, and <see cref="Started"/> completes as it begins.</summary>
        public TaskCompletionSource? Stalled { get; init; }

        public TaskCompletionSource Started { get; } = new();

        public bool ToolsAfterHistory { get; init; }

        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken) => Task.CompletedTask;

        public IAsyncEnumerable<LiteRtLmChunk> SendAsync(LiteRtLmMessage message, int? maxTokens, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LiteRtLmReading(ModelFile, Fingerprint));

        public async Task<LiteRtLmRendering> RenderAsync(LiteRtLmRenderRequest request, CancellationToken cancellationToken)
        {
            if (Stalled is { } stalled)
            {
                Started.TrySetResult();
                await stalled.Task.WaitAsync(cancellationToken);
            }

            lock (Renders)
                Renders.Add(request);
            if (Refuses)
                return new LiteRtLmRendering(Error: "The engine is not loaded.");

            var conversation = request.Conversation;
            var text = new StringBuilder();
            var tools = string.Concat(conversation.Tools.Select(t => $"<|tool>{t.Name} {t.Description}<tool|>"));
            text.Append($"<|turn>system\n{conversation.SystemInstruction}{(ToolsAfterHistory ? "" : tools)}<turn|>\n");
            var messages = request.Last is null ? conversation.Messages : [.. conversation.Messages, request.Last];
            foreach (var message in messages)
                text.Append(Message(message));
            if (ToolsAfterHistory && request.Last is not null)
                text.Append(tools);
            if (messages.Count > 0 && messages[^1].Role != LiteRtLmMessage.ToolRole)
                text.Append("<|turn>model\n");
            return new LiteRtLmRendering(text.ToString());
        }

        private static string Message(LiteRtLmMessage message) => message.Role switch
        {
            LiteRtLmMessage.ToolRole => string.Concat(message.ToolResponses!.Select(r => $"<|tool_response>{r.Name} {r.Content}<tool_response|>")),
            LiteRtLmMessage.Model => $"<|turn>model\n{message.Text}{string.Concat((message.ToolCalls ?? []).Select(c => $"<|tool_call>{c.Name}{c.ArgumentsJson}<tool_call|>"))}<turn|>\n",
            _ => $"<|turn>{message.Role}\n{message.Text}<turn|>\n",
        };

        /// <summary>The text the fake engine renders for a request's messages, written independently of the engine's own code path.</summary>
        public static string Template(IReadOnlyList<LlmMessage> request, IReadOnlyList<LlmToolDefinition> tools)
        {
            var lead = request.TakeWhile(m => m.Role == LlmRole.System).ToList();
            var text = new StringBuilder("<|turn>system\n");
            text.Append(string.Join("\n\n", lead.Select(m => m.Content)));
            foreach (var tool in tools)
                text.Append($"<|tool>{tool.Name} {tool.Description}<tool|>");
            text.Append("<turn|>\n");
            var history = request.Skip(lead.Count).Where(m => m.Role != LlmRole.Assistant || m.Content.Length > 0 || m.ToolCalls is { Count: > 0 }).ToList();
            for (var i = 0; i < history.Count; i++)
            {
                var message = history[i];
                switch (message.Role)
                {
                    case LlmRole.Tool:
                        text.Append($"<|tool_response>{message.ToolName!.Name} {message.Content}<tool_response|>");
                        break;
                    case LlmRole.Assistant:
                        text.Append($"<|turn>model\n{message.Content}");
                        foreach (var call in message.ToolCalls ?? [])
                            text.Append($"<|tool_call>{call.Name.Name}{call.Arguments.GetRawText()}<tool_call|>");
                        text.Append("<turn|>\n");
                        break;
                    default:
                        text.Append($"<|turn>user\n{message.Content}<turn|>\n");
                        break;
                }
            }

            if (history.Count > 0 && history[^1].Role != LlmRole.Tool)
                text.Append("<|turn>model\n");
            return text.ToString();
        }

    }
}
