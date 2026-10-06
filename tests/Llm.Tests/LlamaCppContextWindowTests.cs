using System.Net;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The window a request has comes from the server's <c>/props</c>, re-read once a minute, with the
/// configured value standing only until the server has answered once.
/// </summary>
public class LlamaCppContextWindowTests
{
    private const int Configured = 32768;

    private sealed class Server : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer { get; set; } = () => Props(16384);
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Answer());
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage Props(int nCtx) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$$"""{"total_slots":2,"default_generation_settings":{"n_ctx":{{{nCtx}}},"temperature":0.8}}""")
    };

    private static LlamaCppContextWindow Window(Server server, Clock clock) => new(
        Options.Create(new LlmBackendOptions { Endpoint = "http://model.test:8081", ContextWindow = Configured }),
        Options.Create(new LlamaCppOptions()),
        NullLogger<LlamaCppContextWindow>.Instance,
        server, clock);

    [Fact]
    public async Task ThePerSlotFigureTheServerReports_IsTheWindow()
    {
        var server = new Server();
        using var window = Window(server, new Clock());

        (await window.GetAsync()).Should().Be(16384);
        window.Current.Should().Be(16384);
        server.Asked.Should().Equal("/props");
    }

    [Fact]
    public async Task BeforeTheServerHasAnswered_TheConfiguredWindowStands()
    {
        var server = new Server { Answer = () => throw new HttpRequestException("refused") };
        using var window = Window(server, new Clock());

        window.Current.Should().Be(Configured);
        (await window.GetAsync()).Should().Be(Configured);
    }

    [Fact]
    public async Task WithinAMinute_TheServerIsNotAskedAgain()
    {
        var server = new Server();
        var clock = new Clock();
        using var window = Window(server, clock);

        await window.GetAsync();
        clock.Now += TimeSpan.FromSeconds(59);
        await window.GetAsync();

        server.Asked.Should().HaveCount(1);
    }

    [Fact]
    public async Task AfterAMinute_AServerRestartedWithOtherSlots_IsNoticed()
    {
        var server = new Server();
        var clock = new Clock();
        using var window = Window(server, clock);

        await window.GetAsync();
        server.Answer = () => Props(10922);
        clock.Now += LlamaCppContextWindow.RefreshAfter;

        (await window.GetAsync()).Should().Be(10922);
    }

    [Fact]
    public async Task AServerThatStopsAnswering_LeavesItsLastAnswerStanding_AndIsRetriedSooner()
    {
        var server = new Server();
        var clock = new Clock();
        using var window = Window(server, clock);

        await window.GetAsync();
        server.Answer = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        clock.Now += LlamaCppContextWindow.RefreshAfter;

        (await window.GetAsync()).Should().Be(16384);

        server.Answer = () => Props(8192);
        clock.Now += LlamaCppContextWindow.RetryAfter;
        (await window.GetAsync()).Should().Be(8192);
        server.Asked.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("""{"total_slots":2}""")]
    [InlineData("""{"default_generation_settings":{"n_ctx":0}}""")]
    [InlineData("not json")]
    public async Task AnAnswerWithoutAWindow_IsNotTakenForOne(string body)
    {
        var server = new Server { Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } };
        using var window = Window(server, new Clock());

        (await window.GetAsync()).Should().Be(Configured);
    }
}
