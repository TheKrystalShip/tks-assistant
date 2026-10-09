using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class PushTests
{
    // Pushes go to a recording handler and a person counts as gone the moment their last stream closes.
    private static Action<IServiceCollection> WithPush(RecordingPushService service, ManualClock? clock = null) => services =>
    {
        services.AddHttpClient<WebPushSender>().ConfigurePrimaryHttpMessageHandler(() => service);
        services.Configure<AssistantPluginOptions>(o => o.Push.PresenceGraceSeconds = 0);
        if (clock is not null)
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }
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

    private static async Task<(JsonElement Notice, string Confirm, string Cancel)> NoticeAsync(
        RecordingPushService push, TestBrowser browser, int index = 0)
    {
        await WaitUntilAsync(() => push.Sent.Count > index);
        var notice = browser.Read(push.Sent.ToArray()[index].Body);
        return (notice, notice.TryGetProperty("confirm", out var c) ? c.GetString()! : "", notice.TryGetProperty("cancel", out var x) ? x.GetString()! : "");
    }

    private static async Task<string> TapAsync(PluginFixture fx, string handle)
    {
        using var anonymous = fx.Plugin.GetTestClient();
        var response = await anonymous.PostAsync($"/assistant/push/actions/{handle}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "a service worker has no use for an error status");
        return await response.Content.ReadAsStringAsync();
    }

    // ---- registering a browser ----------------------------------------------------------------

    [Fact]
    public async Task The_application_server_key_is_made_once_and_is_the_same_for_every_caller_and_every_restart()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var first = JsonDocument.Parse(await browser.GetStringAsync("/assistant/push/key")).RootElement;
        var second = JsonDocument.Parse(await fx.Browser("u2", "Dos").GetStringAsync("/assistant/push/key")).RootElement;
        var restarted = await fx.RestartedPluginAsync(null);
        var third = JsonDocument.Parse(await PluginFixture.BrowserOf(restarted).GetStringAsync("/assistant/push/key")).RootElement;

        first.GetProperty("enabled").GetBoolean().Should().BeTrue();
        first.GetProperty("publicKey").GetString().Should().MatchRegex("^[A-Za-z0-9_-]{87}$");
        second.GetProperty("publicKey").GetString().Should().Be(first.GetProperty("publicKey").GetString());
        third.GetProperty("publicKey").GetString().Should().Be(first.GetProperty("publicKey").GetString());
        File.Exists(Path.Combine(fx.Root, "data", "vapid.json")).Should().BeTrue();
    }

    [Fact]
    public async Task The_keys_file_can_be_put_where_the_operator_wants_it()
    {
        string? path = null;
        await using var fx = await new PluginFixture(services: s => s.Configure<AssistantPluginOptions>(o =>
            o.Push.VapidKeysPath = path = Path.Combine(Path.GetTempPath(), "vapid-" + Guid.NewGuid().ToString("N") + ".json"))).StartAsync();
        try
        {
            await fx.Browser().GetStringAsync("/assistant/push/key");

            File.Exists(path).Should().BeTrue();
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(path!).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite, "the private key is the plugin's alone");
        }
        finally
        {
            File.Delete(path!);
        }
    }

    [Fact]
    public async Task A_plugin_with_no_data_directory_says_push_is_off_and_takes_no_subscription()
    {
        await using var fx = await new PluginFixture(services: s =>
            s.Configure<AssistantPluginOptions>(o => o.DataDirectory = "")).StartAsync();
        using var browser = fx.Browser();
        using var device = new TestBrowser();

        var key = JsonDocument.Parse(await browser.GetStringAsync("/assistant/push/key")).RootElement;
        using var subscribe = await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());

        key.GetProperty("enabled").GetBoolean().Should().BeFalse();
        subscribe.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_browser_is_registered_listed_and_forgotten_by_its_owner_alone()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var mine = fx.Browser();
        using var theirs = fx.Browser("u2", "Dos");
        using var device = new TestBrowser();

        using var subscribed = await PostAsync(mine, "/assistant/push/subscribe", device.SubscribeBody());
        subscribed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        JsonDocument.Parse(await mine.GetStringAsync("/assistant/push/devices")).RootElement.GetProperty("endpoints")[0].GetString()
            .Should().Be(device.Endpoint);
        JsonDocument.Parse(await theirs.GetStringAsync("/assistant/push/devices")).RootElement.GetProperty("endpoints").GetArrayLength()
            .Should().Be(0);

        // An endpoint is not a handle on somebody else's device.
        var stranger = new HttpRequestMessage(HttpMethod.Delete, "/assistant/push/subscribe")
        {
            Content = new StringContent($$"""{"endpoint":"{{device.Endpoint}}"}""", Encoding.UTF8, "application/json"),
        };
        (await theirs.SendAsync(stranger)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        fx.PluginServices.GetRequiredService<PushStores>().For("u1").Should().ContainSingle();

        var own = new HttpRequestMessage(HttpMethod.Delete, "/assistant/push/subscribe")
        {
            Content = new StringContent($$"""{"endpoint":"{{device.Endpoint}}"}""", Encoding.UTF8, "application/json"),
        };
        (await mine.SendAsync(own)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        fx.PluginServices.GetRequiredService<PushStores>().For("u1").Should().BeEmpty();
    }

    [Fact]
    public async Task A_browser_signed_into_a_second_account_belongs_to_whoever_registered_it_last()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var device = new TestBrowser();

        await PostAsync(fx.Browser(), "/assistant/push/subscribe", device.SubscribeBody());
        await PostAsync(fx.Browser("u2", "Dos"), "/assistant/push/subscribe", device.SubscribeBody());

        var stores = fx.PluginServices.GetRequiredService<PushStores>();
        stores.For("u1").Should().BeEmpty();
        stores.For("u2").Should().ContainSingle().Which.Subscription.Should().Be(device.Subscription);
    }

    [Fact]
    public async Task The_subscriptions_survive_a_restart()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var device = new TestBrowser();
        await PostAsync(fx.Browser(), "/assistant/push/subscribe", device.SubscribeBody());

        var restarted = await fx.RestartedPluginAsync(null);

        using var browser = PluginFixture.BrowserOf(restarted);
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/push/devices")).RootElement.GetProperty("endpoints")[0].GetString()
            .Should().Be(device.Endpoint);
    }

    [Theory]
    [InlineData("""{"endpoint":"https://push.example/x","p256dh":"a"}""")]
    [InlineData("""{"endpoint":"http://push.example/x","p256dh":"a","auth":"b"}""")]
    [InlineData("""{"endpoint":"not a url","p256dh":"a","auth":"b"}""")]
    [InlineData("""{}""")]
    public async Task A_subscription_without_both_keys_or_an_https_endpoint_is_refused(string body)
    {
        await using var fx = await new PluginFixture().StartAsync();

        using var response = await PostAsync(fx.Browser(), "/assistant/push/subscribe", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- announcing ---------------------------------------------------------------------------

    [Fact]
    public async Task A_proposal_is_announced_to_the_browser_of_a_person_with_no_stream_open_and_only_once()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        push.Sent.Should().ContainSingle().Which.Endpoint.ToString().Should().Be(device.Endpoint);
        var (notice, confirm, cancel) = await NoticeAsync(push, device);
        notice.GetProperty("kind").GetString().Should().Be("confirmation");
        notice.GetProperty("title").GetString().Should().Be("Clear the notebook?");
        notice.GetProperty("body").GetString().Should().Contain("about 10 minutes");
        notice.GetProperty("tag").GetString().Should().Be("assistant-confirmation:" + handle);
        confirm.Should().MatchRegex("^[0-9a-f]{32}$");
        cancel.Should().MatchRegex("^[0-9a-f]{32}$").And.NotBe(confirm);
        notice.ToString().Should().NotContain("Delete every note", "a notification never carries what the plugin holds");
    }

    [Fact]
    public async Task A_person_watching_is_not_interrupted_until_they_walk_away()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();
        var presence = fx.PluginServices.GetRequiredService<PluginPresence>();

        // Another surface of theirs follows the event stream, and shows the proposal inline.
        var watching = await BrowserSse.OpenAsync(fx.Browser(), new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        await ProposeAsync(fx, browser);
        await worker.SweepAsync(CancellationToken.None);
        push.Sent.Should().BeEmpty();

        await watching.DisposeAsync();
        await WaitUntilAsync(() => !presence.PresentWithin("u1", TimeSpan.Zero));
        await worker.SweepAsync(CancellationToken.None);

        push.Sent.Should().ContainSingle("walking away with minutes left is the case this exists for");
    }

    [Fact]
    public async Task Nobody_else_is_told_and_a_person_with_no_browser_is_skipped()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        using var device = new TestBrowser();
        await PostAsync(fx.Browser("u2", "Dos"), "/assistant/push/subscribe", device.SubscribeBody());
        using var browser = fx.Browser();
        await ProposeAsync(fx, browser);

        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);

        push.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lapsed_proposal_is_not_announced_and_a_gone_subscription_is_retired()
    {
        var push = new RecordingPushService(HttpStatusCode.Gone);
        var clock = new ManualClock();
        await using var fx = await new PluginFixture(services: WithPush(push, clock)).StartAsync();
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await ProposeAsync(fx, browser);
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();

        await worker.SweepAsync(CancellationToken.None);
        fx.PluginServices.GetRequiredService<PushStores>().For("u1").Should().BeEmpty("a 410 means the browser is gone for good");

        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        clock.Advance(TimeSpan.FromMinutes(11));
        await worker.SweepAsync(CancellationToken.None);

        push.Sent.Should().ContainSingle("a notification whose buttons are dead before it is drawn is worse than silence");
    }

    [Fact]
    public async Task A_bad_minute_at_the_push_service_costs_a_retry_not_the_notification_or_the_device()
    {
        var push = new RecordingPushService(HttpStatusCode.ServiceUnavailable);
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await ProposeAsync(fx, browser);
        var worker = fx.PluginServices.GetRequiredService<ConfirmationPushWorker>();

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        push.Sent.Should().HaveCount(2);
        fx.PluginServices.GetRequiredService<PushStores>().For("u1").Should().ContainSingle();
    }

    // ---- the buttons --------------------------------------------------------------------------

    [Fact]
    public async Task Confirm_on_a_notification_runs_the_action_once_and_the_outcome_comes_back_as_a_second_push()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        var (_, confirm, cancel) = await NoticeAsync(push, device);

        var answer = JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement;

        answer.GetProperty("ok").GetBoolean().Should().BeTrue();
        answer.GetProperty("message").GetString().Should().Be("Confirmed — running the clear now. I'll let you know how it goes.");
        var (outcome, _, _) = await NoticeAsync(push, device, index: 1);
        outcome.GetProperty("kind").GetString().Should().Be("outcome");
        outcome.GetProperty("title").GetString().Should().Be("Clear the notebook — done");
        outcome.GetProperty("body").GetString().Should().Be("Cleared 2 notes.");
        outcome.GetProperty("tag").GetString().Should().Be("assistant-confirmation:" + handle, "the answer replaces the question on the shade");
        outcome.TryGetProperty("confirm", out _).Should().BeFalse();
        fx.Notes.Of("u1").Should().BeEmpty();

        // Single-use, and taking one button took both.
        JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        JsonDocument.Parse(await TapAsync(fx, cancel)).RootElement.GetProperty("message").GetString()
            .Should().Be("That notification is no longer valid.");
        push.Sent.Should().HaveCount(2, "the action did not run a second time");
        var history = JsonDocument.Parse(await browser.GetStringAsync("/assistant/conversations/c1")).RootElement;
        history.GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation")
            .GetProperty("resolution").GetProperty("status").GetString().Should().Be("confirmed");
    }

    [Fact]
    public async Task Cancel_on_a_notification_discards_the_action_and_voids_the_other_button()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        var (_, confirm, cancel) = await NoticeAsync(push, device);

        var answer = JsonDocument.Parse(await TapAsync(fx, cancel)).RootElement;

        answer.GetProperty("ok").GetBoolean().Should().BeTrue();
        answer.GetProperty("message").GetString().Should().Be("Cancelled.");
        JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        using var late = await ConfirmInChatAsync(browser, handle);
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        fx.Notes.Of("u1").Should().HaveCount(1);
    }

    [Fact]
    public async Task Confirming_in_the_chat_voids_the_buttons_of_the_notification()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: WithPush(push)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        var (_, confirm, _) = await NoticeAsync(push, device);

        (await ConfirmInChatAsync(browser, handle)).StatusCode.Should().Be(HttpStatusCode.OK);

        JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement.GetProperty("message").GetString()
            .Should().Be("That notification is no longer valid.");
        push.Sent.Should().ContainSingle("only the question went out");
    }

    [Fact]
    public async Task A_button_on_a_lapsed_proposal_says_it_is_no_longer_valid()
    {
        var push = new RecordingPushService();
        var clock = new ManualClock();
        await using var fx = await new PluginFixture(services: WithPush(push, clock)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        var (_, confirm, _) = await NoticeAsync(push, device);

        clock.Advance(TimeSpan.FromMinutes(11));
        var answer = JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement;

        answer.GetProperty("ok").GetBoolean().Should().BeFalse();
        fx.Notes.Of("u1").Should().HaveCount(1);
    }

    [Fact]
    public async Task A_button_is_not_a_way_to_act_for_anyone_else_and_an_unknown_one_opens_nothing()
    {
        await using var fx = await new PluginFixture(services: WithPush(new RecordingPushService())).StartAsync();

        var answer = JsonDocument.Parse(await TapAsync(fx, new string('0', 32))).RootElement;

        answer.GetProperty("ok").GetBoolean().Should().BeFalse();
        answer.GetProperty("message").GetString().Should().Be("That notification is no longer valid.");
    }

    [Fact]
    public async Task An_action_that_needs_the_persons_own_session_is_not_run_by_a_button_and_keeps_waiting()
    {
        var push = new RecordingPushService();
        await using var fx = await new PluginFixture(services: s =>
        {
            WithPush(push)(s);
            s.RemoveAll<IPluginTool>();
            s.AddSingleton<IPluginTool>(new TestTool("add_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.AddSingleton<IPluginTool>(new TestTool("list_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.AddSingleton<IPluginTool>(new TestTool("clear_notes", (_, ctx) => ValueTask.FromResult(ctx.Stage(
                "clear", "the notebook", "Delete everything.", run => Task.FromResult(StagedResult.Ok("Cleared.")),
                runsFromNotification: false))));
        }).StartAsync();
        using var device = new TestBrowser();
        using var browser = fx.Browser();
        await PostAsync(browser, "/assistant/push/subscribe", device.SubscribeBody());
        var handle = await ProposeAsync(fx, browser);
        await fx.PluginServices.GetRequiredService<ConfirmationPushWorker>().SweepAsync(CancellationToken.None);
        var (_, confirm, _) = await NoticeAsync(push, device);

        var answer = JsonDocument.Parse(await TapAsync(fx, confirm)).RootElement;

        answer.GetProperty("ok").GetBoolean().Should().BeFalse();
        answer.GetProperty("message").GetString().Should().Contain("cannot be confirmed from a notification");
        using var inChat = await ConfirmInChatAsync(browser, handle);
        inChat.StatusCode.Should().Be(HttpStatusCode.OK, "the action kept waiting where it was staged");
    }

    private static Task<HttpResponseMessage> ConfirmInChatAsync(HttpClient browser, string handle) =>
        PostAsync(browser, "/assistant/confirm", JsonSerializer.Serialize(new { handle, decision = "confirm" }));
}
