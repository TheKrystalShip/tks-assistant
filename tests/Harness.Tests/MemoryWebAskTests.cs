using System.Net;
using System.Net.Http.Json;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Search;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What was read stays on the device: once a conversation has read a memory entry whole, or a photo or document from the
/// agent's mount, <c>web_search</c> and <c>webfetch</c> ask the person before the query or the address leaves, through
/// the permission engine.
/// </summary>
public class MemoryWebAskTests : IDisposable
{
    private const string Una = "user-1";
    private const string Results = """{"query":"q","results":[{"title":"Gate news","url":"https://air.example/b12","content":"Gate B12 moved."}]}""";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "memory-web-ask-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    /// <summary>The search provider: answers one set of results and counts what it was asked.</summary>
    private sealed class StubProvider : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Results, Encoding.UTF8, "application/json") };
        }
    }

    private HarnessFixture Harness(StubProvider provider) => new(
        new Dictionary<string, string?>
        {
            ["WebSearch:Providers:0:Kind"] = "tavily",
            ["WebSearch:Providers:0:ApiKey"] = "k-secret",
            ["WebSearch:StatePath"] = Path.Combine(_directory, "calls"),
        },
        configure: builder =>
        {
            builder.Services.RemoveAll<WebSearchClient>();
            builder.Services.AddSingleton(services => new WebSearchClient(
                services.GetRequiredService<IOptions<WebSearchOptions>>(),
                services.GetRequiredService<WebSearchBudget>(),
                NullLogger<WebSearchClient>.Instance, provider));
        });

    private static async Task<string> ReadyAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        (await client.PutAsJsonAsync(
                HarnessRoutes.Memory(Una, "boarding"),
                new MemoryWrite { Summary = "Boarding pass, Barcelona to Lisbon.", Body = "Booking code QX7Z2P\nGate B12", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return await fx.RegisterAsync(Profiles.Kgsm());
    }

    private static async Task ReplyAsync(HarnessFixture fx, string turnId, Frame asked, string reply)
    {
        using var client = fx.Client();
        (await client.PostAsync(
                HarnessRoutes.PermissionReply(Una, turnId, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
                JsonContent.Create(new PermissionReplyPost { Reply = reply }, AgentContractsJsonContext.Default.PermissionReplyPost)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_conversation_that_read_an_entry_asks_before_a_search_and_searches_once_allowed()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        var hash = await ReadyAsync(fx);
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"boarding"}""")),
            Steps.Call(("web_search", """{"query":"QX7Z2P gate"}""")),
            Steps.Say("Gate B12."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var request = asked.Data.GetProperty("request");
        request.GetProperty("permission").GetString().Should().Be("web_search");
        request.GetProperty("patterns").EnumerateArray().Select(p => p.GetString()).Should().Equal("QX7Z2P gate");
        request.GetProperty("title").GetString().Should().Contain("QX7Z2P gate", "the person sees the words that would leave");
        provider.Bodies.Should().BeEmpty("nothing leaves before the person allows it");

        await ReplyAsync(fx, before.First().Str("turnId")!, asked, PermissionReplies.Once);
        var frames = await stream.ReadToEndAsync();

        provider.Bodies.Should().ContainSingle().Which.Should().Contain("QX7Z2P gate");
        frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).Should().Contain(t => t.Contains("Gate news"));
    }

    [Fact]
    public async Task A_refused_fetch_sends_nothing_and_the_model_reads_that_the_person_said_no()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        var hash = await ReadyAsync(fx);
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"boarding"}""")),
            Steps.Call(("webfetch", """{"url":"https://air.example/QX7Z2P"}""")),
            Steps.Say("Fine."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var request = asked.Data.GetProperty("request");
        request.GetProperty("permission").GetString().Should().Be("webfetch");
        request.GetProperty("title").GetString().Should().Contain("https://air.example/QX7Z2P");

        await ReplyAsync(fx, before.First().Str("turnId")!, asked, PermissionReplies.Reject);
        var frames = await stream.ReadToEndAsync();

        frames.Where(f => f.Type.StartsWith("tool.", StringComparison.Ordinal) && f.Str("text") is not null)
            .Select(f => f.Str("text")!).Should().Contain(t => t.Contains("The person said no to this call."));
        provider.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task A_conversation_that_only_searched_its_memory_does_not_ask()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        var hash = await ReadyAsync(fx);
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"lisbon"}""")),
            Steps.Call(("web_search", """{"query":"lisbon airport gates"}""")),
            Steps.Say("Here."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain(FrameTypes.PermissionAsked, "a search lists summaries; no entry was read whole");
        provider.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_read_in_an_earlier_turn_asks_in_the_same_conversation_and_a_fresh_one_does_not()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        var hash = await ReadyAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"boarding"}""")), Steps.Say("Gate B12."));
        await using (var first = await fx.OpenTurnAsync(hash))
            await first.ReadToEndAsync();

        fx.Scheduler.Enqueue(Steps.Call(("web_search", """{"query":"lisbon weather"}""")), Steps.Say("Sunny."));
        await using (var fresh = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2"))
            (await fresh.ReadToEndAsync()).Select(f => f.Type).Should().NotContain(FrameTypes.PermissionAsked);
        provider.Bodies.Should().ContainSingle();

        fx.Scheduler.Enqueue(Steps.Call(("web_search", """{"query":"lisbon weather"}""")), Steps.Say("Sunny."));
        await using var again = await fx.OpenTurnAsync(hash, messageId: "m3");
        var (asked, before) = await again.UntilAsync(FrameTypes.PermissionAsked);
        asked.Data.GetProperty("request").GetProperty("permission").GetString().Should().Be("web_search");
        await ReplyAsync(fx, before.First().Str("turnId")!, asked, PermissionReplies.Once);
        await again.ReadToEndAsync();
        provider.Bodies.Should().HaveCount(2);
    }

    [Fact]
    public async Task Always_allows_that_query_from_then_on_and_still_asks_for_any_other()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        var hash = await ReadyAsync(fx);
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"boarding"}""")),
            Steps.Call(("web_search", """{"query":"lisbon weather"}""")),
            Steps.Say("Sunny."));
        await using (var first = await fx.OpenTurnAsync(hash))
        {
            var (asked, before) = await first.UntilAsync(FrameTypes.PermissionAsked);
            await ReplyAsync(fx, before.First().Str("turnId")!, asked, PermissionReplies.Always);
            await first.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"boarding"}""")),
            Steps.Call(("web_search", """{"query":"lisbon weather"}""")),
            Steps.Call(("web_search", """{"query":"QX7Z2P"}""")),
            Steps.Say("Sunny."));
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2");
        var (other, _) = await second.UntilAsync(FrameTypes.PermissionAsked);

        other.Data.GetProperty("request").GetProperty("patterns").EnumerateArray().Select(p => p.GetString()).Should().Equal("QX7Z2P");
        provider.Bodies.Should().HaveCount(2, "the query answered always went without asking, in another conversation too");
    }

    // Reads a turn's frames to the first of type, answering the storage calls of the profile's mount as its host would: the
    // picture /phone/pass.png.
    private static async Task<(Frame Found, string TurnId)> HostUntilAsync(HarnessFixture fx, SseStream stream, string type)
    {
        string? turnId = null;
        while (await stream.NextAsync() is { } frame)
        {
            if (frame.Type == "turn.admitted")
                turnId = frame.Str("turnId");
            if (frame.Type == type)
                return (frame, turnId!);
            if (frame.Type != FrameTypes.ToolCalled)
                continue;
            var answer = frame.Str("tool") == AgentFileTools.Bytes
                ? $$"""{"mimeType":"image/png","data":"{{Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47])}}"}"""
                : """{"kind":"picture","mimeType":"image/png","size":4}""";
            (await fx.PostResultAsync(turnId!, frame.Str("callId")!, new ToolResultPost { Text = answer })).EnsureSuccessStatusCode();
        }

        throw new InvalidOperationException($"The turn ended without {type}.");
    }

    [Fact]
    public async Task A_photo_read_from_the_agents_mount_asks_before_every_search_with_no_always_whatever_was_allowed()
    {
        var provider = new StubProvider();
        await using var fx = Harness(provider);
        await ReadyAsync(fx);
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Mount = new AgentMount { Path = "/phone" } });

        // The person always allowed this query after a memory read.
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"boarding"}""")), Steps.Call(("web_search", """{"query":"lisbon weather"}""")), Steps.Say("Sunny."));
        await using (var first = await fx.OpenTurnAsync(hash))
        {
            var (asked, before) = await first.UntilAsync(FrameTypes.PermissionAsked);
            await ReplyAsync(fx, before.First().Str("turnId")!, asked, PermissionReplies.Always);
            await first.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/phone/pass.png"}""")), Steps.Call(("web_search", """{"query":"lisbon weather"}""")), Steps.Say("Sunny."));
        await using (var photo = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2"))
        {
            var (asked, turnId) = await HostUntilAsync(fx, photo, FrameTypes.PermissionAsked);
            var request = asked.Data.GetProperty("request");
            request.GetProperty("always").EnumerateArray().Should().BeEmpty("the ask offers Allow once and Reject");
            request.GetProperty("summary").GetString().Should().Contain("read your photos or documents");
            await ReplyAsync(fx, turnId, asked, PermissionReplies.Once);
            await photo.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(Steps.Call(("web_search", """{"query":"lisbon weather"}""")), Steps.Say("Sunny."));
        await using var again = await fx.OpenTurnAsync(hash, messageId: "m3", conversation: "c2");
        var (later, _) = await again.UntilAsync(FrameTypes.PermissionAsked);
        later.Data.GetProperty("request").GetProperty("always").EnumerateArray().Should().BeEmpty("an earlier turn's photo still asks, every time");
        provider.Bodies.Should().HaveCount(2, "nothing left before the last ask was answered");
    }
}
