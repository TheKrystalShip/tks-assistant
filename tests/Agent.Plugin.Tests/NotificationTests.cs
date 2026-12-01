using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.WebPush;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class NotificationTests
{
    // Pushes go to a recording handler and a person counts as gone the moment their last stream closes.
    private static Action<IServiceCollection> WithPush(RecordingPushService service) => services =>
    {
        services.RemoveAll<WebPushSender>();
        services.AddSingleton(new WebPushSender(new HttpClient(service)));
        services.Configure<AssistantPluginOptions>(o =>
        {
            o.Push.PresenceGraceSeconds = 0;
            o.PublicBaseUrl = "http://localhost/assistant";
        });
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string json) =>
        client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    // The model calls clear_notes, the call asks, and the person walks away from the turn's stream. Returns the
    // turn and the ask.
    private static async Task<(string TurnId, string RequestId)> AskAndLeaveAsync(PluginFixture fx, HttpClient browser)
    {
        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say("Your notebook is clear."));
        await using var stream = await fx.TurnAsync(browser, "clear my notes");
        var (started, _) = await stream.UntilAsync("turn.admitted");
        var (asked, _) = await stream.UntilAsync("permission.asked");
        return (started.Str("turnId")!, asked.Str("request.requestId")!);
    }

    private static async Task WhenGoneAsync(PluginFixture fx)
    {
        var presence = fx.PluginServices.GetRequiredService<PluginPresence>();
        await Eventually.Holds(() => !presence.PresentWithin("u1", TimeSpan.Zero));
    }

    private static async Task<JsonElement> RowAsync(HttpClient browser, string? detailStartsWith = null)
    {
        JsonElement row = default;
        await Eventually.Holds(async () =>
        {
            var page = JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement;
            var items = page.GetProperty("items");
            if (items.GetArrayLength() == 0
                || (detailStartsWith is not null
                    && !(items[0].TryGetProperty("detail", out var d) && d.GetString()!.StartsWith(detailStartsWith, StringComparison.Ordinal))))
                return false;
            row = items[0].Clone();
            return true;
        }, "the notification row reaches that state");
        return row;
    }

    private static string HandleOf(JsonElement push, string id) =>
        push.GetProperty("actions").EnumerateArray().Single(a => a.GetProperty("id").GetString() == id)
            .GetProperty("url").GetString()!.Split('/')[^1];

    private static async Task<JsonElement> TapAsync(PluginFixture fx, string handle)
    {
        using var anonymous = fx.Plugin.GetTestClient();
        var response = await anonymous.PostAsync($"/assistant/push/actions/{handle}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "a service worker has no use for an error status");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> AllowInChatAsync(HttpClient browser, string turnId, string requestId) =>
        PostAsync(browser, $"/assistant/turns/{turnId}/permissions/{requestId}", JsonSerializer.Serialize(new { reply = "once" }));

    [Fact]
    public async Task An_ask_waiting_on_a_person_who_left_is_recorded_once_even_with_no_device()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();
        using var browser = fx.Browser();
        await AskAndLeaveAsync(fx, browser);
        await WhenGoneAsync(fx);
        var worker = fx.PluginServices.GetRequiredService<AskPushWorker>();

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        var page = JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement;
        page.GetProperty("items").GetArrayLength().Should().Be(1);
        var row = page.GetProperty("items")[0];
        row.GetProperty("kind").GetString().Should().Be("proposal");
        row.GetProperty("text").GetString().Should().Be("Clear the notebook?");
        row.GetProperty("detail").GetString().Should().Be("Waiting on you · Delete every note in the notebook.");
        row.GetProperty("data").GetProperty("conversationId").GetString().Should().Be("c1");
        row.GetProperty("url").GetString().Should().Be("/?conversation=c1", "opening it opens the conversation");
    }

    [Fact]
    public async Task A_turn_that_ends_after_its_person_left_tells_them_what_it_answered()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();
        using var browser = fx.Browser();
        var (turnId, requestId) = await AskAndLeaveAsync(fx, browser);
        await WhenGoneAsync(fx);

        (await AllowInChatAsync(browser, turnId, requestId)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var row = await RowAsync(browser, "Done while you were away");
        row.GetProperty("kind").GetString().Should().Be("finished");
        row.GetProperty("text").GetString().Should().Be("Your notebook is clear.");
        row.GetProperty("data").GetProperty("conversationId").GetString().Should().Be("c1");
        row.GetProperty("url").GetString().Should().Be("/?conversation=c1", "opening it opens the conversation");
    }

    [Fact]
    public async Task A_turn_that_ends_while_its_person_watches_tells_nothing()
    {
        // The clock stands still, so a person whose stream closed with the reply is still within the presence grace.
        var clock = new ManualClock();
        await using var fx = await new PluginFixture(services: services =>
        {
            WithPush(new RecordingPushService())(services);
            services.AddSingleton<TimeProvider>(clock);
            services.Configure<AssistantPluginOptions>(o => o.Push.PresenceGraceSeconds = 20);
        }).StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        string turnId;
        await using (var stream = await fx.TurnAsync(browser, "hi"))
        {
            var frames = await stream.ReadToEndAsync();
            frames.Last().Event.Should().Be("turn.final");
            turnId = frames.First().Str("turnId")!;
        }

        await fx.PluginServices.GetRequiredService<PluginTurns>().Find(turnId, "u1")!.Completion;

        JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement
            .GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_person_watching_has_nothing_recorded_until_they_walk_away()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();
        using var browser = fx.Browser();
        var worker = fx.PluginServices.GetRequiredService<AskPushWorker>();

        var watching = await BrowserSse.OpenAsync(fx.Browser(), new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        await AskAndLeaveAsync(fx, browser);
        await worker.SweepAsync(CancellationToken.None);
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement
            .GetProperty("items").GetArrayLength().Should().Be(0);

        await watching.DisposeAsync();
        await WhenGoneAsync(fx);
        await worker.SweepAsync(CancellationToken.None);

        JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement
            .GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Allow_once_on_a_notification_lets_the_call_go_on_and_rewrites_the_row()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await AskAndLeaveAsync(fx, browser);
        await WhenGoneAsync(fx);
        await fx.PluginServices.GetRequiredService<AskPushWorker>().SweepAsync(CancellationToken.None);
        await Eventually.Holds(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);
        question.GetProperty("title").GetString().Should().Be("The assistant");
        question.GetProperty("body").GetString().Should().StartWith("Clear the notebook?");

        var answer = await TapAsync(fx, HandleOf(question, "once"));

        answer.GetProperty("ok").GetBoolean().Should().BeTrue();
        answer.GetProperty("message").GetString().Should().Be("Allowed — the assistant goes on now.");
        await Eventually.Holds(() => fx.Notes.Of("u1").Count == 0, "the call went on and cleared the notebook");
        (await RowAsync(browser, "Allowed")).GetProperty("detail").GetString().Should().Be("Allowed from the notification");
        push.Sent.Should().ContainSingle("only the question is pushed");

        // Single-use, and taking one button took both.
        (await TapAsync(fx, HandleOf(question, "once"))).GetProperty("ok").GetBoolean().Should().BeFalse();
        (await TapAsync(fx, HandleOf(question, "reject"))).GetProperty("message").GetString()
            .Should().Be("That notification is no longer valid.");
    }

    [Fact]
    public async Task Reject_on_a_notification_rejects_the_ask_and_says_so()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await AskAndLeaveAsync(fx, browser);
        await WhenGoneAsync(fx);
        await fx.PluginServices.GetRequiredService<AskPushWorker>().SweepAsync(CancellationToken.None);
        await Eventually.Holds(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);

        var answer = await TapAsync(fx, HandleOf(question, "reject"));

        answer.GetProperty("message").GetString().Should().Be("Rejected.");
        (await RowAsync(browser, "Rejected")).GetProperty("detail").GetString().Should().Be("Rejected from the notification");
        fx.Notes.Of("u1").Should().HaveCount(1);
    }

    [Fact]
    public async Task Answering_in_the_chat_rewrites_the_row_and_voids_the_buttons()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var (turnId, requestId) = await AskAndLeaveAsync(fx, browser);
        await WhenGoneAsync(fx);
        await fx.PluginServices.GetRequiredService<AskPushWorker>().SweepAsync(CancellationToken.None);
        await Eventually.Holds(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);

        (await AllowInChatAsync(browser, turnId, requestId)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RowAsync(browser, "Allowed")).GetProperty("detail").GetString().Should().Be("Allowed");
        (await TapAsync(fx, HandleOf(question, "once"))).GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_that_keeps_nothing_declares_no_kind()
    {
        await using var fx = await new PluginFixture(services: s =>
            s.Configure<AssistantPluginOptions>(o => o.DataDirectory = "")).StartAsync();

        JsonDocument.Parse(await fx.Browser().GetStringAsync("/assistant/notifications/kinds")).RootElement
            .GetProperty("kinds").GetArrayLength().Should().Be(0);
    }
}
