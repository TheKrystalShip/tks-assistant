using System.Net;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Outside.Router;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Harness.Outside.Tests;

/// <summary>OpenRouter in the place of the language model, against a server of the test's own.</summary>
public sealed class RouterTests
{
    private const string Models = """
        {"data":[
        {"id":"a/old","name":"A: Old","created":1,"context_length":50000,"architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"pricing":{"prompt":"0.000002","completion":"0.00001"},"supported_parameters":["tools"],"reasoning":{"mandatory":true,"supported_efforts":["high","low"],"default_effort":"high"}},
        {"id":"a/new","name":"A: New","created":3,"context_length":1000000,"architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"pricing":{"prompt":"-1","completion":"-1"},"supported_parameters":["tools"]},
        {"id":"a/new:batch","name":"A: New (batch)","created":4,"architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"pricing":{"prompt":"0.1","completion":"0.1"},"supported_parameters":["tools"]},
        {"id":"b/blind:free","name":"B: Blind (free)","created":5,"architecture":{"input_modalities":["text"],"output_modalities":["text"]},"pricing":{"prompt":"0","completion":"0"},"supported_parameters":["tools"]},
        {"id":"b/sees:free","name":"B: Sees (free)","created":2,"context_length":64000,"architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"pricing":{"prompt":"0","completion":"0"},"supported_parameters":["tools"]}]}
        """;

    private static readonly LlmToolDefinition Look = new(new Tool("look"), "Looks.", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement);

    /// <summary>OpenRouter, as far as it is asked here.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public Queue<(int Status, string Body)> Answers { get; } = new();
        public string Key { get; set; } = """{"data":{"limit_remaining":10,"free_model_daily_requests":{"used":12,"limit":50,"remaining":38}}}""";
        public string Credits { get; set; } = """{"data":{"total_credits":5,"total_usage":1.254}}""";
        public bool SignedIn { get; set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            request.Headers.Authorization!.ToString().Should().Be("Bearer sk-made-up");
            var (status, body) = !SignedIn ? (401, """{"error":{"code":401,"message":"User not found."}}""")
                : path switch { "/api/v1/models/user" => (200, Models), "/api/v1/key" => (200, Key), "/api/v1/credits" => (200, Credits), _ => Answers.Dequeue() };
            if (path.EndsWith("completions", StringComparison.Ordinal))
                Asked.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private readonly Server _server = new();
    private readonly OutsideOptions _options = new() { Key = "sk-made-up" };
    private RouterStanding _standing = null!;

    private RouterClient Client()
    {
        var options = Options.Create(_options);
        var http = new RouterHttp(options, _server);
        var catalogue = new RouterCatalogue(http, options, TimeProvider.System, NullLogger<RouterCatalogue>.Instance);
        _standing = new RouterStanding(http, catalogue, TimeProvider.System, NullLogger<RouterStanding>.Instance);
        return new RouterClient(http, catalogue, _standing, Options.Create(new LlmBackendOptions()), TimeProvider.System, NullLogger<RouterClient>.Instance) { Pause = TimeSpan.Zero };
    }

    private static string Stream(params string[] chunks) => ": OPENROUTER PROCESSING\n\n" + string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";

    private static async Task<List<LlmStreamChunk>> AllAsync(IAsyncEnumerable<LlmStreamChunk> stream)
    {
        var all = new List<LlmStreamChunk>();
        await foreach (var chunk in stream)
            all.Add(chunk);
        return all;
    }

    [Fact]
    public async Task A_request_names_the_model_and_nothing_of_the_model_server_s_and_its_answer_is_read_in_pieces()
    {
        _options.Options["model"] = "a/old";
        _options.Options["effort"] = "low";
        _server.Answers.Enqueue((200, Stream(
            """{"choices":[{"delta":{"content":"","reasoning":"Hm."}}]}""", """{"choices":[{"delta":{"content":"I look."}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"x1","function":{"name":"look","arguments":"{\"a\""}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":1}"}}]},"finish_reason":"tool_calls"}]}""",
            """{"choices":[],"usage":{"prompt_tokens":900,"completion_tokens":7,"prompt_tokens_details":{"cached_tokens":800}}}""")));

        var said = await AllAsync(Client().ChatStreamAsync([LlmMessage.System("Work."), LlmMessage.User("Look.")], [Look]));

        said.Select(c => c.ThinkingDelta).First().Should().Be("Hm.");
        string.Concat(said.Select(c => c.ContentDelta)).Should().Be("I look.");
        var last = said[^1];
        (last.Done, last.ToolCalls!.Single().Name.Name, last.ToolCalls![0].Arguments.GetRawText(), last.Usage).Should().Be((true, "look", "{\"a\":1}", new LlmUsage(900, 7, 50_000, 800)));
        _server.Asked.Single().Should().StartWith("""{"model":"a/old","stream":true,"messages":[{"role":"system","content":"Work."},{"role":"user","content":"Look."}],"tools":[{"type":"function","function":{"name":"look",""")
            .And.EndWith("""],"reasoning":{"effort":"low"},"stream_options":{"include_usage":true}}""");
    }

    [Fact]
    public async Task What_a_model_thought_before_a_call_goes_back_to_it_with_that_call_and_not_with_an_earlier_one_like_it()
    {
        static string Calls(string signature) => Stream(
            """{"choices":[{"delta":{"reasoning_details":[{"type":"reasoning.text","text":"I ","index":0}]}}]}""",
            $$$$"""{"choices":[{"delta":{"reasoning_details":[{"type":"reasoning.text","text":"see.","signature":"{{{{signature}}}}","index":0}],"tool_calls":[{"index":0,"id":"c","function":{"name":"look","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""");
        var client = Client();
        List<LlmMessage> said = [LlmMessage.User("Look.")];
        foreach (var signature in new[] { "one", "two" })
        {
            _server.Answers.Enqueue((200, Calls(signature)));
            var call = (await AllAsync(client.ChatStreamAsync(said, [Look])))[^1].ToolCalls!.Single() with { Id = "tc_" + said.Count };
            said.Add(LlmMessage.AssistantToolCalls([call]));
            said.Add(LlmMessage.Tool(call.Name, "Nothing.", call.Id));
        }

        _server.Answers.Enqueue((200, Stream("""{"choices":[{"delta":{"content":"Done."}}]}""")));
        await AllAsync(client.ChatStreamAsync(said, [Look]));

        var asked = _server.Asked[^1];
        asked.Should().Contain("""{"type":"reasoning.text","text":"I see.","signature":"one","index":0}""").And.Contain("""{"type":"reasoning.text","text":"I see.","signature":"two","index":0}""");
        asked.IndexOf("\"one\"", StringComparison.Ordinal).Should().BeLessThan(asked.IndexOf("\"two\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_model_that_is_turned_away_is_asked_once_more_and_then_told_as_overloaded()
    {
        const string busy = """{"error":{"code":429,"message":"Provider returned error","metadata":{"raw":"x","provider_name":"Google AI Studio"}}}""";
        var client = Client();
        _server.Answers.Enqueue((429, busy));
        _server.Answers.Enqueue((200, Stream("""{"choices":[{"delta":{"content":"Here."}}]}""")));
        string.Concat((await AllAsync(client.ChatStreamAsync([LlmMessage.User("Hi.")]))).Select(c => c.ContentDelta)).Should().Be("Here.");
        (await _standing.ReadAsync(default)).State.Should().Be(OutsideStates.Ready);

        _server.Answers.Enqueue((429, busy));
        _server.Answers.Enqueue((200, Stream("""{"error":{"code":"overloaded","message":"No."},"choices":[{"delta":{"content":""},"finish_reason":"error"}]}""")));
        (await FluentActions.Awaiting(() => AllAsync(client.ChatStreamAsync([LlmMessage.User("Hi.")]))).Should().ThrowAsync<RouterException>()).Which.Message.Should().StartWith("B: Sees is overloaded.");
        (await _standing.ReadAsync(default)).State.Should().Be(OutsideStates.Busy);
        _server.Asked.Should().HaveCount(4);
    }

    [Fact]
    public async Task It_stands_spent_for_the_free_requests_of_the_day_and_for_the_money_each_by_itself()
    {
        var client = Client();
        _server.Answers.Enqueue((429, """{"error":{"code":429,"message":"Rate limit exceeded: free-models-per-day. Add 10 credits to unlock 1000 free model requests per day"}}"""));
        await FluentActions.Awaiting(() => AllAsync(client.ChatStreamAsync([LlmMessage.User("Hi.")]))).Should().ThrowAsync<RouterException>();
        _server.Key = """{"data":{"limit_remaining":null,"free_model_daily_requests":{"used":50,"limit":50,"remaining":0}}}""";
        var spent = await _standing.ReadAsync(default);
        (spent.State, spent.Lacks, spent.Until!.Value.TimeOfDay, spent.Credits).Should().Be((OutsideStates.Spent, OutsideLacks.FreeRequests, TimeSpan.Zero, 3.74));
        _server.Asked.Should().HaveCount(1, "asking again would not help");
        _server.Key = """{"data":{"free_model_daily_requests":{"used":0,"limit":50,"remaining":50}}}""";
        (await _standing.ReadAsync(default)).State.Should().Be(OutsideStates.Ready, "another day began");

        _options.Options["model"] = "a/new";
        client = Client();
        _server.Answers.Enqueue((402, """{"error":{"code":402,"message":"Insufficient credits"}}"""));
        await FluentActions.Awaiting(() => AllAsync(client.ChatStreamAsync([LlmMessage.User("Hi.")]))).Should().ThrowAsync<RouterException>();
        var poor = await _standing.ReadAsync(default);
        (poor.State, poor.Lacks).Should().Be((OutsideStates.Spent, OutsideLacks.Credits));
    }

    [Fact]
    public async Task It_tells_every_model_of_the_account_the_free_first_and_why_some_cannot_be_chosen()
    {
        _options.Options["model"] = "a/old";
        Client();

        var stands = await _standing.ReadAsync(default);
        stands.State.Should().Be(OutsideStates.Ready);
        stands.Options.Select(o => (o.Id, o.Value)).Should().Equal(("model", "a/old"), ("effort", "high"));
        stands.Options[0].Choices.Select(c => (c.Id, c.Name, c.PriceIn, c.PriceOut, c.Unfit)).Should().Equal(
            ("b/sees:free", "B: Sees", 0, 0, null), ("a/new", "A: New", null, null, null), ("a/old", "A: Old", 2, 10, null),
            ("b/blind:free", "B: Blind", 0, 0, OutsideUnfit.Blind), ("a/new:batch", "A: New (batch)", 100_000, 100_000, OutsideUnfit.Later));
        stands.Options[1].Choices.Select(c => c.Name).Should().Equal("Low", "High");
        var used = stands.Used.Single();
        (used.What, used.Count, used.Most, used.Percent).Should().Be((OutsideLacks.FreeRequests, 12, 50, 24));

        _options.Options["model"] = "b/blind:free";
        Client();
        (await _standing.ReadAsync(default)).Options.Single().Value.Should().Be("b/sees:free", "one that cannot work here does not answer");

        _server.SignedIn = false;
        Client();
        (await _standing.ReadAsync(default)).State.Should().Be(OutsideStates.SignedOut);
    }

    [Fact]
    public async Task It_is_asked_for_the_person_and_not_to_warm_it()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Harness:Outside:Vendor"] = "openrouter", ["Harness:Outside:Key"] = "sk-made-up" }).Build();
        var services = new ServiceCollection().AddLogging();
        TheKrystalShip.Llm.Extensions.ServiceCollectionExtensions.AddLocalLlm(services, settings);
        services.AddOutsideAgent(settings);
        await using var built = services.BuildServiceProvider();

        built.GetRequiredService<ILlmClient>().Should().BeOfType<RouterClient>();
        built.GetRequiredService<IOutsideStanding>().Should().BeOfType<RouterStanding>();
        var presence = built.GetRequiredService<IBackendPresence>();
        (presence.Present, presence.TryEnter()).Should().Be((false, null));
        (await presence.EnterAsync()).Should().NotBeNull();
    }
}
