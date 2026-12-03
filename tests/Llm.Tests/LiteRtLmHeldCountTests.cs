using System.Runtime.CompilerServices;
using System.Text;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Tests.Tokenizers;
using TheKrystalShip.Llm.Tokenizers;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The count of the conversation an on-device engine holds, against an engine host that behaves as LiteRT-LM does: it keeps
/// one conversation, prefills each message sent to it (the whole prompt for a new conversation, the message alone after
/// that), decodes its replies, and counts what it holds. What the host holds is the account the counter is held to.
/// </summary>
public sealed class LiteRtLmHeldCountTests
{
    private const string Model = "/models/fake.litertlm";
    private const string Reminder = "\n\n<system-reminder>The time is 12:00.</system-reminder>";

    private static readonly SentencePieceEncoder Encoder = SentencePieceEncoder.Load(TokenizerFixtures.Model("bpe")).Encoder!;

    private static readonly LlmToolDefinition Timer = LlmToolDefinition.Create(
        new Tool("set_timer"), "Sets a timer for a number of minutes.", new LlmToolParameter("minutes", "How long.", Type: "integer"));

    private static readonly LlmToolDefinition Torch = LlmToolDefinition.Create(new Tool("set_flashlight"), "Turns the light on or off.");

    private static readonly IReadOnlyList<LlmToolDefinition> Tools = [Timer, Torch];

    private readonly HostEngine _engine = new();
    private readonly LiteRtLmHeld _held = new();
    private readonly LiteRtLmClient _client;
    private readonly LiteRtLmTokenCounter _counter;

    public LiteRtLmHeldCountTests()
    {
        _client = new LiteRtLmClient(
            _engine, new FixedWindow(8192), Options.Create(new SchedulerOptions()), NullLogger<LiteRtLmClient>.Instance, _held);
        _counter = new LiteRtLmTokenCounter(
            _engine, NullLogger<LiteRtLmTokenCounter>.Instance, _ => SentencePieceEncoder.Load(TokenizerFixtures.Model("bpe")), _held);
    }

    private static LlmMessage System() => LlmMessage.System("You are an assistant on a phone.");

    private static LlmMessage Calls(string tool, string arguments) =>
        LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool(tool), ToolArguments.Parse(arguments), "call_1")]);

    private static LlmMessage Result(string tool, string text) => new(LlmRole.Tool, text) { ToolName = new Tool(tool) };

    private async Task<LlmUsage> SendAsync(IReadOnlyList<LlmMessage> request, string reply)
    {
        if (reply.Length > 0 || _engine.NextCalls is null)
            _engine.Replies.Enqueue(reply);
        LlmUsage? usage = null;
        await foreach (var chunk in _client.ChatStreamAsync(request, Tools))
            usage = chunk.Usage ?? usage;
        return usage!;
    }

    // The request the next turn would open with, replayed from the stored history: no reminder on any message.
    private Task<TokenCount?> CountAsync(IReadOnlyList<LlmMessage> history, TokenCountBasis basis, bool itemized = true) =>
        _counter.CountAsync(new TokenCountRequest(history, Tools, Itemized: itemized, Basis: basis));

    // Two turns: the second goes on from the engine's conversation, and each person's message went with a reminder.
    private async Task<(List<LlmMessage> Replayed, LlmUsage Second)> TwoTurnsAsync()
    {
        await SendAsync([System(), LlmMessage.User("hi" + Reminder)], "Hello there.");
        var second = await SendAsync(
            [System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you" + Reminder)], "Fine, thanks.");
        return ([System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you"), LlmMessage.Assistant("Fine, thanks.")], second);
    }

    [Fact]
    public async Task A_held_conversation_is_counted_as_held_with_the_reminders_it_was_sent_with()
    {
        var (replayed, _) = await TwoTurnsAsync();

        var held = (await CountAsync(replayed, TokenCountBasis.Held))!;
        var asReplayed = (await CountAsync(replayed, TokenCountBasis.Replayed))!;

        held.Total.Should().Be(_engine.Held, "the total is the engine's own count of what it holds");
        asReplayed.Total.Should().NotBe(_engine.Held, "the replayed request is not what the engine holds");
        held.Messages[3].Should().Be(
            Encoder.Count(HostEngine.Turn("user", "how are you" + Reminder) + "<|turn>model\n"), "the line is the engine's prefill of the message as sent");
        held.Messages[3].Should().BeGreaterThan(asReplayed.Messages[3], "the reminder is held and the replay does not carry it");
    }

    [Fact]
    public async Task The_lines_of_a_held_conversation_add_up_to_its_total()
    {
        var (replayed, _) = await TwoTurnsAsync();

        var held = (await CountAsync(replayed, TokenCountBasis.Held))!;

        held.Messages.Should().HaveCount(replayed.Count);
        held.Messages.Should().OnlyContain(t => t >= 0);
        (held.Messages.Sum() + held.Tools.Sum()).Should().Be(held.Total);
        held.Tools.Should().HaveCount(2).And.OnlyContain(t => t > 0);
        held.Messages[4].Should().Be(Encoder.Count("Fine, thanks.") + HostEngine.EndOfTurn, "a reply is the tokens the model decoded");
    }

    [Fact]
    public async Task The_results_of_a_turns_calls_are_held_as_one_message_and_split_among_their_lines()
    {
        _engine.NextCalls = [new LiteRtLmToolCall("set_timer", """{"minutes":3}"""), new LiteRtLmToolCall("set_flashlight", "{}")];
        var calls = LlmMessage.AssistantToolCalls(
        [
            new LlmToolCall(new Tool("set_timer"), ToolArguments.Parse("""{"minutes":3}"""), "call_1"),
            new LlmToolCall(new Tool("set_flashlight"), ToolArguments.Parse("{}"), "call_2"),
        ]);
        await SendAsync([System(), LlmMessage.User("when and light?" + Reminder)], "");
        var history = new List<LlmMessage>
        {
            System(), LlmMessage.User("when and light?"), calls, Result("set_timer", "Set for three minutes."), Result("set_flashlight", "The light is on."),
        };
        await SendAsync([System(), LlmMessage.User("when and light?" + Reminder), calls, history[3], history[4]], "Done.");

        _engine.Continued.Should().BeTrue("the results went to the conversation the engine held");
        var held = (await CountAsync([.. history, LlmMessage.Assistant("Done.")], TokenCountBasis.Held))!;

        held.Total.Should().Be(_engine.Held);
        (held.Messages.Sum() + held.Tools.Sum()).Should().Be(held.Total);
        held.Messages[3].Should().BePositive();
        held.Messages[4].Should().Be(
            Encoder.Count(HostEngine.Result("set_flashlight", "The light is on.")), "a result after the first is what it adds to the held messages");
        (held.Messages[3] + held.Messages[4]).Should().Be(
            Encoder.Count(HostEngine.Result("set_timer", "Set for three minutes.") + HostEngine.Result("set_flashlight", "The light is on.")),
            "the two results are the one message the engine prefilled");
    }

    [Fact]
    public async Task A_request_the_engine_kept_is_counted_as_it_was_sent_and_meets_what_the_engine_reports()
    {
        var (_, second) = await TwoTurnsAsync();
        var sent = new List<LlmMessage>
        {
            System(), LlmMessage.User("hi" + Reminder), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you" + Reminder),
        };

        var counted = (await CountAsync(sent, TokenCountBasis.Sent, itemized: false))!;

        _engine.Continued.Should().BeTrue("the second request went on from the engine's conversation");
        counted.Total.Should().Be(second.PromptTokens, "a kept request is compared with what the engine reports, as an opened one is");
    }

    [Fact]
    public async Task A_kept_request_whose_count_differs_from_the_engines_is_seen_to_differ()
    {
        await SendAsync([System(), LlmMessage.User("hi" + Reminder)], "Hello there.");
        _engine.Misreports = 3;
        var second = await SendAsync(
            [System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you" + Reminder)], "Fine.");

        var counted = (await CountAsync(
            [System(), LlmMessage.User("hi" + Reminder), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you" + Reminder)],
            TokenCountBasis.Sent, itemized: false))!;

        counted.Total.Should().Be(second.PromptTokens - 3);
    }

    [Fact]
    public async Task A_conversation_the_engine_does_not_hold_counts_the_request_the_next_turn_opens_with()
    {
        var history = new List<LlmMessage> { System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("again") };

        var held = (await CountAsync(history, TokenCountBasis.Held))!;
        var replayed = (await CountAsync(history, TokenCountBasis.Replayed))!;

        held.Should().BeEquivalentTo(replayed);
        held.Total.Should().Be(Encoder.StartTokens + Encoder.Count(HostEngine.Prompt(System().Content, Tools, history.Skip(1).ToList())));
    }

    [Fact]
    public async Task A_history_other_than_the_one_the_engine_holds_counts_the_request_replayed()
    {
        var (replayed, _) = await TwoTurnsAsync();
        var compacted = new List<LlmMessage> { System(), LlmMessage.User("Summary of what was said."), LlmMessage.Assistant("Fine, thanks.") };

        var held = (await CountAsync(compacted, TokenCountBasis.Held))!;

        held.Should().BeEquivalentTo((await CountAsync(compacted, TokenCountBasis.Replayed))!);
        (await CountAsync(replayed, TokenCountBasis.Held))!.Total.Should().Be(_engine.Held, "the conversation it holds is still counted when asked for");
    }

    [Fact]
    public async Task A_conversation_the_engine_reports_another_size_for_is_counted_replayed()
    {
        var (replayed, _) = await TwoTurnsAsync();
        _engine.Held += 5;

        var held = (await CountAsync(replayed, TokenCountBasis.Held))!;

        held.Total.Should().Be((await CountAsync(replayed, TokenCountBasis.Replayed))!.Total);
    }

    [Fact]
    public async Task A_conversation_the_host_opened_again_is_counted_from_the_messages_it_was_opened_with()
    {
        await SendAsync([System(), LlmMessage.User("hi" + Reminder)], "Hello there.");
        _engine.ReopenNext = true;
        await SendAsync(
            [System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you" + Reminder)], "Fine, thanks.");

        var held = (await CountAsync(
            [System(), LlmMessage.User("hi"), LlmMessage.Assistant("Hello there."), LlmMessage.User("how are you"), LlmMessage.Assistant("Fine, thanks.")],
            TokenCountBasis.Held))!;

        held.Total.Should().Be(_engine.Held);
        (held.Messages.Sum() + held.Tools.Sum()).Should().Be(held.Total);
    }

    private sealed class FixedWindow(int tokens) : ILlmContextWindow
    {
        public int Current => tokens;

        public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(tokens);
    }

    /// <summary>
    /// An engine host: it renders as a chat template would (the instruction, the tools, each message between turn markers
    /// and the prompt that invites a reply after anything but a tool result), prefills what it is sent, decodes the replies it
    /// is given and ends each with one token, and counts what it holds.
    /// </summary>
    private sealed class HostEngine : ILiteRtLmEngine
    {
        /// <summary>The token a reply ends with.</summary>
        public const int EndOfTurn = 1;

        private LiteRtLmConversation? _open;
        private readonly List<LiteRtLmMessage> _sent = [];
        private bool _prefilled;

        public Queue<string> Replies { get; } = new();

        /// <summary>What the host's conversation holds now, which a host can be made to report differently.</summary>
        public int Held { get; set; }

        /// <summary>Added to the prompt tokens the host reports, to make its account differ from the rendering.</summary>
        public int Misreports { get; set; }

        public bool ReopenNext { get; set; }

        /// <summary>The calls the next answer makes instead of text.</summary>
        public List<LiteRtLmToolCall>? NextCalls { get; set; }

        public bool Continued { get; private set; }

        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
        {
            _open = conversation;
            _sent.Clear();
            _prefilled = false;
            Held = 0;
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var reopened = ReopenNext;
            if (reopened)
            {
                ReopenNext = false;
                _open = _open! with { Messages = [.. _open.Messages, .. _sent] };
                _sent.Clear();
                _prefilled = false;
                Held = 0;
            }

            Continued = _prefilled;
            var prefill = _prefilled ? Turn(message) + (message.Role == LiteRtLmMessage.ToolRole ? "" : "<|turn>model\n") : Render(new LiteRtLmRenderRequest(_open!, message));
            var prompt = Held + (_prefilled ? 0 : Encoder.StartTokens) + Encoder.Count(prefill);
            var calls = NextCalls;
            NextCalls = null;
            var reply = calls is null && Replies.Count > 0 ? Replies.Dequeue() : "";
            var decoded = Encoder.Count(reply) + Encoder.Count(string.Concat((calls ?? []).Select(c => c.Name + c.ArgumentsJson))) + EndOfTurn;
            Held = prompt + decoded;
            _prefilled = true;
            _sent.Add(message);
            _sent.Add(new LiteRtLmMessage(LiteRtLmMessage.Model, reply, ToolCalls: calls));
            if (reply.Length > 0)
                yield return new LiteRtLmChunk(Text: reply);
            if (calls is not null)
                yield return new LiteRtLmChunk(ToolCalls: calls);
            yield return new LiteRtLmChunk(Done: true, PromptTokens: prompt + Misreports, ResponseTokens: decoded, Prefill: prefill, Reopened: reopened);
        }

        public Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LiteRtLmReading(Model, "plain", _prefilled ? Held : null));

        public Task<LiteRtLmRendering> RenderAsync(LiteRtLmRenderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new LiteRtLmRendering(Render(request)));

        private static string Render(LiteRtLmRenderRequest request)
        {
            var conversation = request.Conversation;
            var text = new StringBuilder("<|turn>system\n" + conversation.SystemInstruction);
            foreach (var tool in conversation.Tools)
                text.Append($"<|tool>{tool.Name} {tool.Description}<tool|>");
            text.Append("<turn|>\n");
            var messages = request.Last is null ? conversation.Messages : [.. conversation.Messages, request.Last];
            foreach (var message in messages)
                text.Append(Turn(message));
            if (messages.Count > 0 && messages[^1].Role != LiteRtLmMessage.ToolRole)
                text.Append("<|turn>model\n");
            return text.ToString();
        }

        public static string Result(string tool, string text) => $"<|tool_response>{tool} {text}<tool_response|>";

        public static string Turn(string role, string text) => $"<|turn>{role}\n{text}<turn|>\n";

        private static string Turn(LiteRtLmMessage message) => message.Role switch
        {
            LiteRtLmMessage.ToolRole => string.Concat(message.ToolResponses!.Select(r => $"<|tool_response>{r.Name} {r.Content}<tool_response|>")),
            LiteRtLmMessage.Model => $"<|turn>model\n{message.Text}{string.Concat((message.ToolCalls ?? []).Select(c => $"<|tool_call>{c.Name}{c.ArgumentsJson}<tool_call|>"))}<turn|>\n",
            _ => Turn(message.Role, message.Text ?? ""),
        };

        /// <summary>The prompt a request renders to when a conversation is opened from it, as the host would.</summary>
        public static string Prompt(string system, IReadOnlyList<LlmToolDefinition> tools, IReadOnlyList<LlmMessage> history)
        {
            var text = new StringBuilder("<|turn>system\n" + system);
            foreach (var tool in tools)
                text.Append($"<|tool>{tool.Name} {tool.Description}<tool|>");
            text.Append("<turn|>\n");
            foreach (var message in history)
                text.Append(Turn(message.Role == LlmRole.Assistant ? LiteRtLmMessage.Model : LiteRtLmMessage.User, message.Content));
            return text.Append("<|turn>model\n").ToString();
        }
    }
}
