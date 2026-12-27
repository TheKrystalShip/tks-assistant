using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Relay;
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

    [Fact]
    public async Task A_message_reaches_the_harness_as_the_person_s_with_what_they_may_do()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = _ => ["assistant:images"];
        fx.Harness.Answer("POST", "/people/una/conversations", 201, """{"id":"c9","title":"","createdAt":"2026-12-01T12:00:00Z","lastActivityAt":"2026-12-01T12:00:00Z"}""");
        fx.Harness.Answer("GET", "/people/una/conversations/c9/rules", 200, """{"rules":[]}""");
        fx.Harness.Answer("GET", "/people/una/conversations/c9/shell", 200, """{"commands":[]}""");
        fx.Harness.Answer("GET", "/people/una/conversations/c9/monitors", 200, """{"monitors":[]}""");
        fx.Harness.Answer("GET", "/commands", 200, """{"commands":[]}""");
        var site = Una(fx);
        site.DefaultRequestHeaders.Add("X-Time-Zone", "Europe/Madrid");
        using var socket = await OpenAsync(fx, await AskAsync(site));

        await SendAsync(socket, Initialize);
        (await UntilAsync(socket, "\"id\":1")).Should().Contain("\"protocolVersion\":2");
        await SendAsync(socket, """{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"/","_meta":{"thekrystalship.com/sessionId":"c9"}}}""");
        (await UntilAsync(socket, "\"id\":2")).Should().Contain("\"sessionId\":\"c9\"");
        await SendAsync(socket, """{"jsonrpc":"2.0","id":3,"method":"session/prompt","params":{"sessionId":"c9","prompt":[{"type":"text","text":"Hello"},{"type":"resource_link","name":"a.png","uri":"tks-file:f1"}]}}""");
        await Eventually.Holds(() => fx.Harness.Calls.Any(c => c is { Method: "POST", Path: "/turns" }), "the message is sent on");

        fx.Harness.Calls.Single(c => c is { Method: "POST", Path: "/people/una/conversations" }).Body.Should().Contain("\"c9\"");
        var turn = JsonSerializer.Deserialize(fx.Harness.Calls.Single(c => c.Path == "/turns").Body, AgentContractsJsonContext.Default.TurnRequest)!;
        (turn.Person.Subject, turn.ConversationId, turn.Prompt, turn.TimeZone, turn.MayDraw, turn.MayManageKnowledge)
            .Should().Be(("una", "c9", "Hello", "Europe/Madrid", true, false));
        turn.Attachments.Should().Equal("f1");
        fx.Harness.Calls.Where(c => c.Path == "/turns" || c.Path.Contains("/conversations", StringComparison.Ordinal))
            .Should().OnlyContain(c => c.Agent == "galley");
    }

    [Fact]
    public async Task A_page_that_comes_back_is_given_what_it_missed_and_nothing_twice()
    {
        await using var fx = new FrontFixture();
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
        await using var fx = new FrontFixture();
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
        await using var fx = new FrontFixture();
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
        await using var fx = new FrontFixture();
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
        await using var fx = new FrontFixture();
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
