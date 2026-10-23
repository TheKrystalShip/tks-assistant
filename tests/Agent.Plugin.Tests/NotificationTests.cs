using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.WebPush;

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

    private static async Task<string> ProposeAsync(PluginFixture fx, HttpClient browser)
    {
        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say("I've proposed clearing it. Confirm to go ahead."));
        await using var stream = await fx.TurnAsync(browser, "clear my notes");
        return (await stream.ReadToEndAsync()).Single(f => f.Event == "proposal").Str("handle")!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition never held.");
            await Task.Delay(10);
        }
    }

    private static async Task<JsonElement> RowAsync(HttpClient browser, string? detailStartsWith = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var page = JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement;
            var items = page.GetProperty("items");
            if (items.GetArrayLength() > 0
                && (detailStartsWith is null
                    || (items[0].TryGetProperty("detail", out var d) && d.GetString()!.StartsWith(detailStartsWith, StringComparison.Ordinal))))
                return items[0].Clone();
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The row never reached that state.");
            await Task.Delay(10);
        }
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

    private static Task<HttpResponseMessage> ConfirmInChatAsync(HttpClient browser, string handle) =>
        PostAsync(browser, "/assistant/confirm", JsonSerializer.Serialize(new { handle, decision = "confirm" }));

    [Fact]
    public async Task A_proposal_waiting_on_a_person_who_left_is_recorded_once_even_with_no_device()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();
        using var browser = fx.Browser();
        var handle = await ProposeAsync(fx, browser);
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        var page = JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement;
        page.GetProperty("items").GetArrayLength().Should().Be(1);
        var row = page.GetProperty("items")[0];
        row.GetProperty("kind").GetString().Should().Be("proposal");
        row.GetProperty("text").GetString().Should().Be("Clear the notebook?");
        row.GetProperty("detail").GetString().Should().StartWith("Waiting on you").And.Contain("about 10 minutes");
        row.GetProperty("data").GetProperty("conversationId").GetString().Should().Be("c1");
        handle.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_person_watching_has_nothing_recorded_until_they_walk_away()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();
        using var browser = fx.Browser();
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();
        var presence = fx.PluginServices.GetRequiredService<PluginPresence>();

        var watching = await BrowserSse.OpenAsync(fx.Browser(), new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        await ProposeAsync(fx, browser);
        await worker.SweepAsync(CancellationToken.None);
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement
            .GetProperty("items").GetArrayLength().Should().Be(0);

        await watching.DisposeAsync();
        await WaitUntilAsync(() => !presence.PresentWithin("u1", TimeSpan.Zero));
        await worker.SweepAsync(CancellationToken.None);

        JsonDocument.Parse(await browser.GetStringAsync("/assistant/notifications")).RootElement
            .GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Confirm_on_a_notification_runs_the_action_and_the_outcome_replaces_the_question()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        await WaitUntilAsync(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);
        question.GetProperty("title").GetString().Should().Be("The assistant");
        question.GetProperty("body").GetString().Should().StartWith("Clear the notebook?");

        var answer = await TapAsync(fx, HandleOf(question, "confirm"));

        answer.GetProperty("ok").GetBoolean().Should().BeTrue();
        answer.GetProperty("message").GetString().Should().Be("Confirmed — running the clear now. I'll let you know how it goes.");
        var row = await RowAsync(browser, "Confirmed from the notification");
        row.GetProperty("detail").GetString().Should().Be("Confirmed from the notification · Cleared 2 notes.");
        await WaitUntilAsync(() => push.Sent.Count > 1);
        device.Read(push.Sent.ToArray()[1].Body).GetProperty("tag").GetString()
            .Should().Be(question.GetProperty("tag").GetString(), "the outcome replaces the question on the shade");
        fx.Notes.Of("u1").Should().BeEmpty();

        // Single-use, and taking one button took both.
        (await TapAsync(fx, HandleOf(question, "confirm"))).GetProperty("ok").GetBoolean().Should().BeFalse();
        (await TapAsync(fx, HandleOf(question, "cancel"))).GetProperty("message").GetString()
            .Should().Be("That notification is no longer valid.");
    }

    [Fact]
    public async Task Cancel_on_a_notification_declines_and_says_so_without_a_second_push()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        await WaitUntilAsync(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);

        var answer = await TapAsync(fx, HandleOf(question, "cancel"));

        answer.GetProperty("message").GetString().Should().Be("Cancelled.");
        (await RowAsync(browser, "Declined")).GetProperty("detail").GetString().Should().Be("Declined");
        push.Sent.Should().ContainSingle();
        fx.Notes.Of("u1").Should().HaveCount(1);
    }

    [Fact]
    public async Task Confirming_in_the_chat_rewrites_the_row_and_voids_the_buttons()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        await WaitUntilAsync(() => push.Sent.Count > 0);
        var question = device.Read(push.Sent.ToArray()[0].Body);

        (await ConfirmInChatAsync(browser, handle)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await RowAsync(browser, "Confirmed")).GetProperty("detail").GetString().Should().Be("Confirmed · Cleared 1 notes.");
        (await TapAsync(fx, HandleOf(question, "confirm"))).GetProperty("ok").GetBoolean().Should().BeFalse();
        push.Sent.Should().ContainSingle("only an outcome confirmed from the notification is pushed");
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
