using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using FluentAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

public sealed record FakeTemplateBody
{
    [JsonPropertyName("messages")] public List<FakeTemplateMessage> Messages { get; init; } = [];
    [JsonPropertyName("tools")] public List<FakeTemplateTool>? Tools { get; init; }
    [JsonPropertyName("chat_template_kwargs")] public Dictionary<string, bool>? Kwargs { get; init; }
}

public sealed record FakeTemplateMessage
{
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("content")] public string Content { get; init; } = "";
    [JsonPropertyName("tool_calls")] public List<FakeTemplateTool>? Calls { get; init; }
}

public sealed record FakeTemplateTool
{
    [JsonPropertyName("function")] public FakeTemplateFunction Function { get; init; } = new();
}

public sealed record FakeTemplateFunction
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
}

public sealed record FakeRendered
{
    [JsonPropertyName("prompt")] public string Prompt { get; init; } = "";
}

public sealed record FakeTokenizeBody
{
    [JsonPropertyName("content")] public string Content { get; init; } = "";
    [JsonPropertyName("add_special")] public bool AddSpecial { get; init; }
    [JsonPropertyName("parse_special")] public bool ParseSpecial { get; init; }
}

public sealed record FakeTokens
{
    [JsonPropertyName("tokens")] public List<int> Tokens { get; init; } = [];
}

[JsonSerializable(typeof(FakeTemplateBody))]
[JsonSerializable(typeof(FakeRendered))]
[JsonSerializable(typeof(FakeTokenizeBody))]
[JsonSerializable(typeof(FakeTokens))]
public sealed partial class FakeServerJson : JsonSerializerContext;

/// <summary>
/// The token counter against a fake llama-server: a chat template that writes each message between markers and the
/// tools after the first message's content, and a tokenizer that reads each marker, word, number and symbol as one token.
/// </summary>
public sealed class LlamaCppTokenCounterTests
{
    private static readonly Regex Piece = new(@"<\|[a-z]+\|>|[A-Za-z]+|[0-9]+|[^\sA-Za-z0-9]", RegexOptions.Compiled);

    /// <summary>The llama-server: renders and tokenizes, and remembers what it was asked.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];

        public bool Failing { get; set; }

        /// <summary>When set, every request waits for it before it is answered, so concurrent requests answer together.</summary>
        public Task? Release { get; set; }

        public bool ToolsPerUserMessage { get; set; }

        /// <summary>Completes when the first request reaches the server.</summary>
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Asked(string path) => Requests.Count(r => r.Path == path);

        public static string Render(FakeTemplateBody body, bool toolsPerUserMessage = false)
        {
            var text = new StringBuilder();
            for (var i = 0; i < body.Messages.Count; i++)
            {
                text.Append($"<|{body.Messages[i].Role}|>{body.Messages[i].Content}");
                foreach (var call in body.Messages[i].Calls ?? [])
                    text.Append("<|call|>").Append(call.Function.Name);
                if ((i == 0 || (toolsPerUserMessage && body.Messages[i].Role == "user")) && body.Tools is { Count: > 0 } tools)
                    text.Append("<|tools|>").Append(string.Join(' ', tools.Select(t => t.Function.Name)));
                text.Append("<|end|>");
            }

            text.Append("<|model|>");
            if (body.Kwargs is { } kwargs && kwargs.TryGetValue("enable_thinking", out var think) && !think)
                text.Append("<|nothink|>");
            return text.ToString();
        }

        public static int Tokens(string text, bool special = true) => Piece.Matches(text).Count + (special ? 1 : 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = await request.Content!.ReadAsStringAsync(ct);
            lock (Requests)
                Requests.Add((path, text));
            Reached.TrySetResult();
            if (Release is { } release)
                await release;
            if (Failing)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            if (path == "/apply-template")
            {
                var body = JsonSerializer.Deserialize(text, FakeServerJson.Default.FakeTemplateBody)!;
                // As llama-server answers: "Cannot continue an assistant message that contains tool calls."
                if (body.Messages[^1].Calls is { Count: > 0 })
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return Json(JsonSerializer.Serialize(new FakeRendered { Prompt = Render(body, ToolsPerUserMessage) }, FakeServerJson.Default.FakeRendered));
            }

            var tokenize = JsonSerializer.Deserialize(text, FakeServerJson.Default.FakeTokenizeBody)!;
            tokenize.AddSpecial.Should().BeTrue("the counter reads the prompt as a chat request does");
            tokenize.ParseSpecial.Should().BeTrue();
            return Json(JsonSerializer.Serialize(
                new FakeTokens { Tokens = [.. Enumerable.Range(0, Tokens(tokenize.Content, tokenize.AddSpecial))] }, FakeServerJson.Default.FakeTokens));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private readonly Server _server = new();
    private readonly CapturingLogger<LlamaCppTokenCounter> _log = new();

    private LlamaCppTokenCounter Counter(ModelProfileSource? model = null)
    {
        var backend = Options.Create(new LlmBackendOptions { Endpoint = "http://model.test:8081", Model = "m" });
        var llamaCpp = Options.Create(new LlamaCppOptions());
        return new LlamaCppTokenCounter(
            new LlamaCppContextWindow(backend, llamaCpp, NullLogger<LlamaCppContextWindow>.Instance), backend, llamaCpp, _log, model, _server);
    }

    private static LlmToolDefinition ToolOf(string name) => TestTools.Of(name)[0];

    private static List<LlmMessage> Conversation() =>
    [
        LlmMessage.System("You help with game servers."),
        LlmMessage.User("Is terraria running"),
        LlmMessage.Assistant("Checking now"),
        LlmMessage.User("Thanks 42"),
    ];

    // What the server tokenizes for the whole request, asked of the server's own functions.
    private static int WholeRequest(IReadOnlyList<LlmMessage> messages, params string[] tools) =>
        Server.Tokens(Server.Render(new FakeTemplateBody
        {
            Messages = [.. messages.Select(m => new FakeTemplateMessage { Role = m.Role.ToString().ToLowerInvariant(), Content = m.Content })],
            Tools = tools.Length == 0 ? null : [.. tools.Select(t => new FakeTemplateTool { Function = new FakeTemplateFunction { Name = t } })],
            Kwargs = new Dictionary<string, bool> { ["enable_thinking"] = false },
        }));

    private static readonly LlmRequestOptions NoThinking = new() { Think = false };

    [Fact]
    public async Task The_lines_add_up_to_the_tokenization_of_the_whole_rendered_request()
    {
        var messages = Conversation();
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(messages, [ToolOf("get_status"), ToolOf("stop_server")], NoThinking, Itemized: true)))!;

        var whole = WholeRequest(messages, "get_status", "stop_server");
        count.Total.Should().Be(whole);
        (count.Messages.Sum() + count.Tools.Sum()).Should().Be(whole);
        count.Messages.Should().HaveCount(4);
        count.Tools.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_message_counts_the_difference_of_two_prefixes()
    {
        var messages = Conversation();
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(messages, null, NoThinking, Itemized: true)))!;

        // A message adds its two markers and its words. The first also carries what the template writes around the whole
        // prompt: the beginning-of-text token and the markers that invite the reply and switch reasoning off.
        count.Messages[1].Should().Be(1 + 3 + 1);
        count.Messages[2].Should().Be(1 + 2 + 1);
        count.Messages[3].Should().Be(1 + 2 + 1);
        count.Messages[0].Should().Be(1 + 1 + 6 + 1 + 2);
        count.Tools.Should().BeEmpty();
    }

    [Fact]
    public async Task A_system_message_joined_into_the_first_has_a_line_of_its_own()
    {
        var messages = Conversation();
        messages.Insert(1, LlmMessage.System("Una likes tea"));
        using var counter = Counter(ModelProfileSource.Declared("gemma4", "12b"));

        var count = (await counter.CountAsync(new TokenCountRequest(messages, [ToolOf("get_status")], NoThinking, Itemized: true)))!;

        count.Messages.Should().Equal(1 + 1 + 6 + 1 + 2, 3, 1 + 3 + 1, 1 + 2 + 1, 1 + 2 + 1);
        (count.Messages.Sum() + count.Tools.Sum()).Should().Be(count.Total);
    }

    [Fact]
    public async Task A_call_is_counted_with_its_result_since_no_prompt_ends_on_one()
    {
        List<LlmMessage> messages =
        [
            .. Conversation(),
            LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("recall"), ToolArguments.Of(("query", "boat")), "tc_1")]),
            LlmMessage.Tool(new Tool("recall"), "Meltemi", "tc_1"),
            LlmMessage.Assistant("It is Meltemi"),
        ];
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(messages, null, NoThinking, Itemized: true)))!;

        // The call's two markers, its own and its name; then the result's two markers and its word.
        count.Messages.Skip(4).Should().Equal(0, 1 + 1 + 1 + 1 + (1 + 1 + 1), 1 + 3 + 1);
        count.Messages.Sum().Should().Be(count.Total);
    }

    [Fact]
    public async Task Each_tool_adds_the_difference_of_the_first_message_rendered_with_it_and_without_it()
    {
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(
            Conversation(), [ToolOf("get_status"), ToolOf("stop_server")], NoThinking, Itemized: true)))!;

        // "<|tools|>" and the first name, then one more name: a name is its words, and "get_status" is get, _, status.
        count.Tools.Should().Equal(1 + 3, 3);
    }

    [Fact]
    public async Task The_parts_of_the_system_message_are_counted_as_prefixes_of_it()
    {
        var system = "Base rules apply. <plugin>Kgsm things</plugin> Skills: backup";
        var messages = new List<LlmMessage> { LlmMessage.System(system), LlmMessage.User("hi") };
        int[] offsets = [system.IndexOf(" <plugin>", StringComparison.Ordinal), system.IndexOf(" Skills", StringComparison.Ordinal), system.Length];
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(messages, null, NoThinking, Itemized: true, offsets)))!;

        count.SystemPrefixes.Should().Equal(
            Server.Tokens(system[..offsets[0]], special: false),
            Server.Tokens(system[..offsets[1]], special: false),
            Server.Tokens(system, special: false));
        count.SystemPrefixes[2].Should().BeLessThan(count.Messages[0]);
    }

    [Fact]
    public async Task A_count_of_the_total_alone_asks_the_server_once()
    {
        using var counter = Counter();

        var count = (await counter.CountAsync(new TokenCountRequest(Conversation(), [ToolOf("get_status")], NoThinking)))!;

        count.Total.Should().Be(WholeRequest(Conversation(), "get_status"));
        count.Messages.Should().BeEmpty();
        _server.Asked("/apply-template").Should().Be(1);
        _server.Asked("/tokenize").Should().Be(1);
    }

    [Fact]
    public async Task A_second_count_of_unchanged_history_makes_no_request()
    {
        var messages = Conversation();
        var tools = new[] { ToolOf("get_status") };
        using var counter = Counter();
        await counter.CountAsync(new TokenCountRequest(messages, tools, NoThinking, Itemized: true));
        var asked = _server.Requests.Count;

        var again = await counter.CountAsync(new TokenCountRequest([.. messages], tools, NoThinking, Itemized: true));

        again!.Total.Should().Be(WholeRequest(messages, "get_status"));
        _server.Requests.Count.Should().Be(asked);
    }

    [Fact]
    public async Task A_conversation_that_grew_counts_only_what_is_new()
    {
        var messages = Conversation();
        using var counter = Counter();
        await counter.CountAsync(new TokenCountRequest(messages, null, NoThinking, Itemized: true));
        var asked = _server.Requests.Count;
        messages.Add(LlmMessage.Assistant("It is running"));

        var grown = (await counter.CountAsync(new TokenCountRequest(messages, null, NoThinking, Itemized: true)))!;

        // The whole request and its one new prefix, each one render and one tokenize; the same counts as the first
        // request's, which the cache holds.
        _server.Requests.Count.Should().Be(asked + 2);
        grown.Total.Should().Be(WholeRequest(messages));
        grown.Messages.Take(4).Should().Equal((await counter.CountAsync(new TokenCountRequest(Conversation(), null, NoThinking, Itemized: true)))!.Messages);
    }

    [Fact]
    public async Task Reasoning_changes_the_prompt_and_so_the_count()
    {
        using var counter = Counter();

        var off = await counter.CountAsync(new TokenCountRequest(Conversation(), null, new LlmRequestOptions { Think = false }));
        var on = await counter.CountAsync(new TokenCountRequest(Conversation(), null, new LlmRequestOptions { Think = true }));

        off!.Total.Should().Be(on!.Total + 1, "the server writes one more marker when reasoning is off");
    }

    [Fact]
    public async Task A_server_that_fails_leaves_the_count_unavailable_and_nothing_remembered()
    {
        using var counter = Counter();
        _server.Failing = true;

        var failed = await counter.CountAsync(new TokenCountRequest(Conversation(), null, NoThinking));
        _server.Failing = false;
        var recovered = await counter.CountAsync(new TokenCountRequest(Conversation(), null, NoThinking));

        failed.Should().BeNull();
        recovered!.Total.Should().Be(WholeRequest(Conversation()));
        _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);
        _log.Entries.Should().Contain(e => e.Message.Contains("counts tokens again"));
    }

    [Fact]
    public async Task Counts_that_fail_together_are_one_warning()
    {
        using var counter = Counter();
        var release = new TaskCompletionSource();
        _server.Failing = true;
        _server.Release = release.Task;

        var together = Enumerable.Range(0, 8).Select(_ => counter.CountAsync(new TokenCountRequest(Conversation(), null, NoThinking))).ToList();
        await _server.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.SetResult();
        var results = await Task.WhenAll(together);

        results.Should().OnlyContain(r => r == null);
        _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Parts_that_do_not_add_up_to_the_rendered_prompt_are_not_trusted()
    {
        _server.ToolsPerUserMessage = true;
        using var counter = Counter();

        var count = await counter.CountAsync(new TokenCountRequest(Conversation(), [ToolOf("get_status")], NoThinking, Itemized: true));

        count.Should().BeNull("a template that writes the tools again with every user message costs more than the first message shows");
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("do not add up"));
    }

    [Fact]
    public async Task A_backend_without_a_counter_is_unavailable()
    {
        (await new NoTokenCounter().CountAsync(new TokenCountRequest(Conversation(), null))).Should().BeNull();
    }

    [Fact]
    public async Task A_tool_rounds_replayed_reasoning_is_counted_as_the_request_sends_it()
    {
        var replaying = ModelProfileSource.Of(ModelProfileResolver.Resolve(null, null,
            new ModelProfileSettings { LlamaCpp = new DialectSettings { ReasoningReplay = ReasoningReplay.ReasoningContent } }));
        List<LlmMessage> messages =
        [
            LlmMessage.System("You help with game servers."),
            LlmMessage.User("Is terraria running"),
            LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("get_status"), ToolArguments.Of(("server", "terraria")), "tc_1")]) with
            {
                Reasoning = "Check terraria first.",
            },
            LlmMessage.Tool(new Tool("get_status"), "Running.", "tc_1"),
        ];
        using var counter = Counter(replaying);

        await counter.CountAsync(new TokenCountRequest(messages, [ToolOf("get_status")], new LlmRequestOptions { Think = true }));

        _server.Requests.Where(r => r.Path == "/apply-template").Should().Contain(r => r.Body.Contains("\"reasoning_content\":\"Check terraria first.\""));
    }
}
