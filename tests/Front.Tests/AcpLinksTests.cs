using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Hosting;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>The Agent Client Protocol for a site's page: who opens a socket, and what a page that lost one is given when it comes back.</summary>
public class AcpLinksTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":2,"info":{"name":"page","version":"1"},"capabilities":{}}}""";

    private static string Unknown(int id) => $$"""{"jsonrpc":"2.0","id":{{id}},"method":"no/such","params":{ } }""";

    private static async Task<AcpOpened> AskAsync(HttpClient site, string? link = null, long received = 0)
    {
        var answer = await site.PostAsync("/acp", JsonContent.Create(new AcpOpenBody(link, received), FrontJsonContext.Default.AcpOpenBody));
        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await answer.Content.ReadFromJsonAsync(FrontJsonContext.Default.AcpOpened))!;
    }

    private static Task<WebSocket> OpenAsync(FrontFixture fx, AcpOpened opened, string? origin = FrontFixture.GalleyOrigin) =>
        fx.SocketAsync("/acp?ticket=" + opened.Ticket, origin);

    private static HttpClient Una(FrontFixture fx) => fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience, lives: TimeSpan.FromHours(2)), FrontFixture.GalleyOrigin);

    private static Task SendAsync(WebSocket socket, string message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    // The next message; null when the socket is over.
    private static async Task<string?> NextAsync(WebSocket socket)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        var buffer = new byte[64 * 1024];
        try
        {
            var part = await socket.ReceiveAsync(buffer, ceiling.Token);
            return part.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, part.Count);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException)
        {
            return null;
        }
    }

    private static async Task<string> UntilAsync(WebSocket socket, string part)
    {
        while (await NextAsync(socket) is { } message)
            if (message.Contains(part, StringComparison.Ordinal))
                return message;
        throw new InvalidOperationException($"The socket ended without {part}.");
    }

    /// <summary>The harness's end of the connections: it keeps whose each was said to be, and gives every message back.</summary>
    private sealed class HarnessEnd : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly CancellationTokenSource _gone = new();

        public ConcurrentQueue<(string Agent, AcpOpening Opening)> Openings { get; } = new();

        public HarnessEnd()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.UseWebSockets();
            _app.Map(HarnessRoutes.Acp, ServeAsync);
            _app.StartAsync().GetAwaiter().GetResult();
        }

        public FrontFixture Front() => new(configure: builder =>
        {
            builder.Services.RemoveAll<HarnessClient>();
            builder.Services.AddSingleton(new HarnessClient(_app.GetTestClient(), (agent, cancellationToken) =>
            {
                if (_gone.IsCancellationRequested)
                    throw new WebSocketException("There is no harness.");
                var client = _app.GetTestServer().CreateWebSocketClient();
                client.ConfigureRequest = request => request.Headers[HarnessClient.AgentHeader] = agent;
                return client.ConnectAsync(new Uri("ws://localhost" + HarnessRoutes.Acp), cancellationToken);
            }));
        });

        /// <summary>The harness goes away, and its connections with it.</summary>
        public void Go() => _gone.Cancel();

        private async Task ServeAsync(HttpContext http)
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            try
            {
                while (await WebSocketMessages.ReadAsync(socket, int.MaxValue, _gone.Token) is { } message)
                    if (message.Type == WebSocketMessageType.Binary)
                    {
                        // The front's own reading of the person gives them no name, and is no page of theirs.
                        if (JsonSerializer.Deserialize(message.Bytes, AgentContractsJsonContext.Default.AcpOpening)! is { DisplayName.Length: > 0 } opening)
                            Openings.Enqueue((http.Request.Headers[HarnessClient.AgentHeader]!, opening));
                    }
                    else
                        await socket.SendAsync(message.Bytes, WebSocketMessageType.Text, true, _gone.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            Go();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_harness_is_told_whose_the_messages_are_and_given_them_as_they_came()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        fx.Auth.AssistantActions = _ => ["assistant:images"];
        var site = Una(fx);
        site.DefaultRequestHeaders.Add("X-Time-Zone", "Europe/Madrid");
        var first = await AskAsync(site);
        using (var socket = await OpenAsync(fx, first))
        {
            await SendAsync(socket, Unknown(1));
            (await NextAsync(socket)).Should().Be(Unknown(1));
            // A page that says whose it is says nothing: what it sends reaches the harness as a message of the client's.
            const string Forged = """{"subject":"rae","mayDraw":true}""";
            await socket.SendAsync(Encoding.UTF8.GetBytes(Forged), WebSocketMessageType.Binary, true, CancellationToken.None);
            (await NextAsync(socket)).Should().Be(Forged);
        }

        var said = new AcpOpening
        {
            Subject = "una", DisplayName = "Person una", Surface = true, TimeZone = "Europe/Madrid", Source = "Galley Site", MayDraw = true,
        };
        // The page is there from its socket's first moment to its last.
        await Eventually.Holds(() => harness.Openings.Count == 3, "the harness is told that the page is gone");
        harness.Openings.Should().Equal(("galley", said with { Watches = true }), ("galley", said), ("galley", said with { Watches = true }));

        // The person has gone elsewhere, and comes back to the same link.
        site.DefaultRequestHeaders.Remove("X-Time-Zone");
        site.DefaultRequestHeaders.Add("X-Time-Zone", "Asia/Tokyo");
        (await AskAsync(site, first.Link, received: 2)).Resumed.Should().BeTrue();
        await Eventually.Holds(() => harness.Openings.Count == 4, "the harness is told what changed");
        harness.Openings.Last().Should().Be(("galley", said with { TimeZone = "Asia/Tokyo", Watches = true }));
    }

    [Fact]
    public async Task A_harness_that_goes_ends_the_link_and_one_that_is_away_opens_none()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var site = Una(fx);
        using var socket = await OpenAsync(fx, await AskAsync(site));
        harness.Go();
        (await NextAsync(socket)).Should().BeNull();

        var refused = await site.PostAsync("/acp", JsonContent.Create(new AcpOpenBody(null, 0), FrontJsonContext.Default.AcpOpenBody));
        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_page_that_comes_back_is_given_what_it_missed_and_nothing_twice()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var site = Una(fx);
        var first = await AskAsync(site);
        using (var lost = await OpenAsync(fx, first))
        {
            await SendAsync(lost, Initialize);
            await SendAsync(lost, Unknown(2));
            await SendAsync(lost, Unknown(3));
            await UntilAsync(lost, "\"id\":3");
        }

        // The page saw one of the three answers before its connection went.
        var again = await AskAsync(site, first.Link, received: 1);
        (again.Link, again.Resumed, again.Received).Should().Be((first.Link, true, 3));
        using var socket = await OpenAsync(fx, again);
        (await NextAsync(socket)).Should().Contain("\"id\":2");
        (await NextAsync(socket)).Should().Contain("\"id\":3");
        await SendAsync(socket, Unknown(4));
        (await NextAsync(socket)).Should().Contain("\"id\":4");
    }

    [Fact]
    public async Task Coming_back_takes_the_link_from_the_socket_that_had_it()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var site = Una(fx);
        var first = await AskAsync(site);
        using var asleep = await OpenAsync(fx, first);

        var second = await AskAsync(site, first.Link);
        (await NextAsync(asleep)).Should().BeNull();
        using var socket = await OpenAsync(fx, second);
        await SendAsync(socket, Initialize);
        (await NextAsync(socket)).Should().Contain("\"id\":1");
    }

    [Fact]
    public async Task A_ticket_opens_one_socket_soon_and_from_the_page_it_was_given_to()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var site = Una(fx);
        Func<string, string?, Func<Task>> opening = (ticket, origin) => () => fx.SocketAsync("/acp?ticket=" + ticket, origin);

        await opening("", FrontFixture.GalleyOrigin).Should().ThrowAsync<InvalidOperationException>();
        await opening((await AskAsync(site)).Ticket, "https://elsewhere.test").Should().ThrowAsync<InvalidOperationException>();
        await opening((await AskAsync(site)).Ticket, null).Should().ThrowAsync<InvalidOperationException>();

        var late = await AskAsync(site);
        fx.Clock.Advance(AcpLinks.TicketLife + TimeSpan.FromSeconds(1));
        await opening(late.Ticket, FrontFixture.GalleyOrigin).Should().ThrowAsync<InvalidOperationException>();

        var good = await AskAsync(site);
        using var socket = await OpenAsync(fx, good);
        await opening(good.Ticket, FrontFixture.GalleyOrigin).Should().ThrowAsync<InvalidOperationException>();

        // Asking again takes back the ticket that was given before.
        var before = await AskAsync(site);
        await AskAsync(site, before.Link);
        await opening(before.Ticket, FrontFixture.GalleyOrigin).Should().ThrowAsync<InvalidOperationException>();

        (await fx.Client().PostAsync("/acp", JsonContent.Create(new AcpOpenBody(null, 0), FrontJsonContext.Default.AcpOpenBody)))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_link_is_gone_on_with_by_its_person_at_its_agent_alone()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var opened = await AskAsync(Una(fx));

        foreach (var other in new[] { fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience)), fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience)) })
        {
            var theirs = await AskAsync(other, opened.Link);
            theirs.Resumed.Should().BeFalse();
            theirs.Link.Should().NotBe(opened.Link);
        }

        (await AskAsync(Una(fx), opened.Link)).Resumed.Should().BeTrue();
        (await AskAsync(Una(fx), opened.Link, received: 5)).Resumed.Should().BeFalse("more than was sent is another link's count");
    }

    [Fact]
    public async Task A_link_outlives_its_sign_in_and_ends_when_nobody_comes_back()
    {
        await using var harness = new HarnessEnd();
        await using var fx = harness.Front();
        var site = Una(fx);
        var first = await AskAsync(site);
        using var socket = await OpenAsync(fx, first);
        await SendAsync(socket, Initialize);
        await UntilAsync(socket, "\"id\":1");
        var presence = fx.Services.GetRequiredService<PresenceBook>();
        presence.PresentWithin("galley", "una", TimeSpan.Zero).Should().BeTrue();

        // The assistant's token lives five minutes: the page signs in anew and goes on.
        fx.Clock.Advance(TimeSpan.FromMinutes(6));
        (await NextAsync(socket)).Should().BeNull();
        await Eventually.Holds(() => !presence.PresentWithin("galley", "una", TimeSpan.Zero), "the person has no socket");
        (await AskAsync(site, first.Link, received: 1)).Resumed.Should().BeTrue();

        fx.Clock.Advance(AcpLinks.Kept + TimeSpan.FromSeconds(1));
        (await AskAsync(site, first.Link, received: 1)).Resumed.Should().BeFalse();
    }
}
