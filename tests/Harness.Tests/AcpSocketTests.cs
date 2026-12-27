using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The Agent Client Protocol on the harness's socket: whose a connection is, and that a conversation held on it is the harness's own.</summary>
public class AcpSocketTests
{
    private static readonly AcpOpening Page = new()
    {
        Subject = "user-1", DisplayName = "Una", Surface = true, TimeZone = "Europe/Madrid", MayDraw = true,
    };

    private static async Task<AcpSocket> OpenAsync(HarnessFixture fx, AcpOpening opening)
    {
        var socket = new AcpSocket(await AcpSocket.ConnectAsync(fx.Client(agent: null), "kgsm", CancellationToken.None));
        await socket.OpenAsync(opening, CancellationToken.None);
        return socket;
    }

    private static Task AskAsync(AcpSocket socket, int id, string method, string parameters) => socket.SendAsync(
        Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}"""), CancellationToken.None);

    private static Task InitializeAsync(AcpSocket socket) =>
        AskAsync(socket, 1, "initialize", """{"protocolVersion":2,"info":{"name":"test","version":"1"},"capabilities":{}}""");

    private static async Task<List<string>> UntilAsync(AcpSocket socket, string part)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        var told = new List<string>();
        while (await socket.ReadAsync(ceiling.Token) is { } message)
        {
            told.Add(Encoding.UTF8.GetString(message));
            if (told[^1].Contains(part, StringComparison.Ordinal))
                return told;
        }

        throw new InvalidOperationException($"The connection ended without {part}. It told:\n{string.Join('\n', told)}");
    }

    [Fact]
    public async Task A_message_opens_a_turn_of_the_person_s_and_any_other_client_reads_it_in_the_history()
    {
        await using var fx = new HarnessFixture(listening: true);
        await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Good morning."));
        using var page = await OpenAsync(fx, Page);
        await InitializeAsync(page);
        await AskAsync(page, 2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Hello there"}]}""");

        var told = await UntilAsync(page, "\"stopReason\"");
        told.Should().Contain(m => m.Contains("Good morning."));
        told[^1].Should().Contain("\"stopReason\":\"end_turn\"");
        var turnId = Regex.Match(told.Single(m => m.Contains("\"id\":2,")), "turnId\":\"([^\"]+)\"").Groups[1].Value;
        var turn = fx.Services.GetRequiredService<LocalHarness>().FindOf("kgsm", "user-1", turnId)!.Request;
        (turn.Person.DisplayName, turn.TimeZone, turn.MayDraw, turn.MayManageKnowledge).Should().Be(("Una", "Europe/Madrid", true, false));

        using var editor = await OpenAsync(fx, new AcpOpening { Subject = "user-1", DisplayName = "Una", Folder = "/home/una" });
        await InitializeAsync(editor);
        await AskAsync(editor, 2, "session/list", "{}");
        (await UntilAsync(editor, "\"id\":2,"))[^1].Should().Contain("\"sessionId\":\"c1\",\"cwd\":\"/home/una\"");
        await AskAsync(editor, 3, "session/resume", """{"sessionId":"c1","cwd":"/work","replayFrom":{"type":"start"}}""");
        var replayed = await UntilAsync(editor, "\"id\":3,");
        replayed.Should().Contain(m => m.Contains("user_message") && m.Contains("Hello there")).And.Contain(m => m.Contains("Good morning."));
    }

    [Fact]
    public async Task What_the_person_may_do_is_what_the_opener_said_last()
    {
        await using var fx = new HarnessFixture(listening: true);
        await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Yes."));
        using var page = await OpenAsync(fx, Page);
        await InitializeAsync(page);
        await UntilAsync(page, "\"id\":1,");
        await page.OpenAsync(Page with { TimeZone = "Asia/Tokyo", MayDraw = false }, CancellationToken.None);
        await AskAsync(page, 2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Hello"}]}""");

        var turnId = Regex.Match((await UntilAsync(page, "\"id\":2,"))[^1], "turnId\":\"([^\"]+)\"").Groups[1].Value;
        var turn = fx.Services.GetRequiredService<LocalHarness>().FindOf("kgsm", "user-1", turnId)!.Request;
        (turn.TimeZone, turn.MayDraw).Should().Be(("Asia/Tokyo", false));
        await UntilAsync(page, "\"stopReason\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_ends_after_its_page_has_gone_is_owed_a_notice_and_one_whose_page_is_back_is_not(bool back)
    {
        await using var fx = new HarnessFixture(listening: true);
        await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Good morning."));
        using var page = await OpenAsync(fx, Page);
        await InitializeAsync(page);
        await AskAsync(page, 2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Hello there"}]}""");
        await UntilAsync(page, "\"id\":2,");

        // The connection stands all the while: only its opener's word of the page changes.
        await page.OpenAsync(Page with { Watches = true }, CancellationToken.None);
        if (back)
            await page.OpenAsync(Page, CancellationToken.None);
        // What is asked after an opening is answered after it was taken.
        await AskAsync(page, 3, "session/options", """{"sessionId":"c1","cwd":"/"}""");
        await UntilAsync(page, "\"id\":3,");
        gate.SetResult();
        await UntilAsync(page, "\"stopReason\"");

        await Eventually.Holds(() => fx.Core.RunningTurnsOf("kgsm", "user-1").Turns.Count == 0, "the turn is over");
        fx.Core.Notices("kgsm", "user-1").Notices.Select(n => n.Kind).Should().Equal(back ? [] : [NoticeKinds.TurnEnded]);
    }

    [Fact]
    public async Task A_connection_that_does_not_say_whose_it_is_is_ended()
    {
        await using var fx = new HarnessFixture(listening: true);
        using var silent = new AcpSocket(await AcpSocket.ConnectAsync(fx.Client(agent: null), "kgsm", CancellationToken.None));
        await InitializeAsync(silent);
        (await silent.ReadAsync(CancellationToken.None)).Should().BeNull();
        using var nobody = await OpenAsync(fx, new AcpOpening());
        (await nobody.ReadAsync(CancellationToken.None)).Should().BeNull();

        var unknown = () => AcpSocket.ConnectAsync(fx.Client(agent: null), "nope", CancellationToken.None);
        await unknown.Should().ThrowAsync<WebSocketException>();
    }

    [Fact]
    public async Task A_client_that_has_said_all_is_given_its_answers_and_a_harness_that_stops_waits_for_none()
    {
        await using var fx = new HarnessFixture(listening: true);
        using var done = await OpenAsync(fx, Page);
        await InitializeAsync(done);
        await done.CloseAsync(CancellationToken.None);
        await UntilAsync(done, "\"id\":1,");
        (await done.ReadAsync(CancellationToken.None)).Should().BeNull();

        using var open = await OpenAsync(fx, Page);
        await InitializeAsync(open);
        await UntilAsync(open, "\"id\":1,");
        await fx.StopAsync().WaitAsync(Eventually.Ceiling);
    }
}
