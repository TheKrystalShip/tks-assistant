using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Confirmations;
using TheKrystalShip.Agent.Service.Push;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// Registering a browser, and the anonymous route a notification's buttons reach. The button route is
/// the one place an action runs with no session, so most of what these pin is what it refuses.
/// </summary>
public sealed class PushEndpointTests : IAsyncLifetime
{
    private readonly TestHost _host = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static readonly ConfirmationStager Stager = new("local", "pusher", "Pusher");

    private IPushSubscriptionStore Subscriptions => _host.Services.GetRequiredService<IPushSubscriptionStore>();

    private IPushActionStore Buttons => _host.Services.GetRequiredService<IPushActionStore>();

    private static TestAction Restart => new("restart", "factorio", "Saturday game");

    /// <summary>An action waiting on <see cref="Stager"/>, and the button of <paramref name="verb"/> a notification would carry for it.</summary>
    private (string Held, string Button) Staged(PushActionVerb verb)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var held = _host.Push.Stage(Restart, Stager, expires);
        var button = Buttons.Mint(verb, held, Stager, TestBrowser.Endpoint, expires);
        return (held, button);
    }

    private async Task<PushActionResponse> TapAsync(string button)
    {
        var response = await _host.Anonymous().PostAsync($"/push/actions/{button}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "every outcome is said in the body");
        return (await response.Content.ReadFromJsonAsync<PushActionResponse>())!;
    }

    // --- Registering a browser ----------------------------------------------------------------

    [Fact]
    public async Task TheRegistrationRoutes_RequireACaller()
    {
        var anonymous = _host.Anonymous();
        (await anonymous.GetAsync("/push/key")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/push/devices")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsJsonAsync("/push/subscribe", new PushSubscribeRequest("https://x", "k", "a")))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheKey_IsTheHostsOneVapidKey_AndSaysWhetherAnythingWouldBeSent()
    {
        var key = await _host.As("keyholder").GetFromJsonAsync<PushKeyResponse>("/push/key");

        key!.PublicKey.Should().Be(Subscriptions.Keys().PublicKey);
        key.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Subscribing_RegistersTheBrowserToTheCaller_AndListsIt()
    {
        var client = _host.As("subscriber");
        var browser = TestBrowser.Subscription();

        var response = await client.PostAsJsonAsync("/push/subscribe",
            new PushSubscribeRequest(browser.Endpoint, browser.P256dh, browser.Auth));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<PushDevicesResponse>("/push/devices"))!.Endpoints
            .Should().Equal(TestBrowser.Endpoint);
        Subscriptions.For("subscriber").Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, "k", "a", "A subscription needs an endpoint and both keys.")]
    [InlineData("https://push.example/x", "", "a", "A subscription needs an endpoint and both keys.")]
    [InlineData("http://push.example/x", "k", "a", "A push endpoint must be an absolute https URL.")]
    [InlineData("not a url", "k", "a", "A push endpoint must be an absolute https URL.")]
    public async Task Subscribing_RefusesWhatCannotBeAPushEndpoint(string? endpoint, string p256dh, string auth, string error)
    {
        var response = await _host.As("careless").PostAsJsonAsync("/push/subscribe",
            new PushSubscribeRequest(endpoint, p256dh, auth));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("error").GetString().Should().Be(error);
    }

    [Fact]
    public async Task Unsubscribing_ForgetsOnlyTheCallersOwnBrowser_AndIsIdempotent()
    {
        Subscriptions.Register("owner", TestBrowser.Subscription(), null);

        var stranger = new HttpRequestMessage(HttpMethod.Delete, "/push/subscribe")
        {
            Content = JsonContent.Create(new PushUnsubscribeRequest(TestBrowser.Endpoint)),
        };
        stranger.Headers.Add(TestHost.UserHeader, "stranger");
        stranger.Headers.Add(TestHost.ActionsHeader, TestHost.Chat);
        (await _host.Anonymous().SendAsync(stranger)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Subscriptions.For("owner").Should().ContainSingle("an endpoint is not a handle on somebody else's device");

        for (var i = 0; i < 2; i++)
        {
            var mine = new HttpRequestMessage(HttpMethod.Delete, "/push/subscribe")
            {
                Content = JsonContent.Create(new PushUnsubscribeRequest(TestBrowser.Endpoint)),
            };
            mine.Headers.Add(TestHost.UserHeader, "owner");
            mine.Headers.Add(TestHost.ActionsHeader, TestHost.Chat);
            (await _host.Anonymous().SendAsync(mine)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        Subscriptions.For("owner").Should().BeEmpty();
    }

    // --- A notification's buttons -------------------------------------------------------------

    [Fact]
    public async Task AButtonNobodyMinted_IsNoLongerValid()
    {
        var answer = await TapAsync("0123456789abcdef0123456789abcdef");

        answer.Should().Be(new PushActionResponse(false, "That notification is no longer valid."));
    }

    [Fact]
    public async Task Confirming_RunsTheActionAsItsStager_AndSaysOnlyThatItStarted()
    {
        Subscriptions.Register(Stager.UserId, TestBrowser.Subscription(), null);
        var (held, button) = Staged(PushActionVerb.Confirm);

        var answer = await TapAsync(button);

        answer.Should().Be(new PushActionResponse(true, "Confirmed — running the restart now. I'll let you know how it goes."));
        _host.Push.Holds(held).Should().BeFalse("the action is consumed by being approved");

        // The verdict comes back as a second push to the device that approved it.
        await WaitUntil(() => !_host.PushService.Sent.IsEmpty);
        _host.Push.Executed.Should().ContainSingle().Which.Approver.OwnerKey.Should().Be(Stager.UserId);
        _host.PushService.Sent.Should().ContainSingle().Which.ToString().Should().Be(TestBrowser.Endpoint);
    }

    [Fact]
    public async Task AButtonIsSingleUse()
    {
        var (_, button) = Staged(PushActionVerb.Confirm);

        (await TapAsync(button)).Ok.Should().BeTrue();
        (await TapAsync(button)).Should().Be(new PushActionResponse(false, "That notification is no longer valid."));
    }

    [Fact]
    public async Task Cancelling_ConsumesTheAction_AndRunsNothing()
    {
        var (held, button) = Staged(PushActionVerb.Cancel);

        var answer = await TapAsync(button);

        answer.Should().Be(new PushActionResponse(true, "Cancelled."));
        _host.Push.Holds(held).Should().BeFalse();
        _host.Push.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task AnActionSettledElsewhere_HasAlreadyBeenHandled()
    {
        var (held, button) = Staged(PushActionVerb.Confirm);
        _host.Push.TryTake(held, new AssistantCaller(Stager.UserId, Stager.DisplayName), out _);

        var answer = await TapAsync(button);

        answer.Should().Be(new PushActionResponse(false, "That action has already been handled or has expired."));
    }

    [Fact]
    public async Task SomebodyTheHostNoLongerLetsAct_IsRefused_EvenToCancel()
    {
        _host.Callers.Disabled.Add(Stager.UserId);
        var (held, button) = Staged(PushActionVerb.Cancel);

        var answer = await TapAsync(button);

        answer.Should().Be(new PushActionResponse(false, "You are no longer allowed to run that action."));
        _host.Push.Holds(held).Should().BeTrue();
    }

    [Fact]
    public async Task AnActionTheStagerMayNoLongerRun_IsRefusedAtTheTap()
    {
        // Access is asked of the host at the tap: a grant removed since staging is gone now.
        _host.Push.Allowed = false;
        var (_, button) = Staged(PushActionVerb.Confirm);

        var answer = await TapAsync(button);

        answer.Should().Be(new PushActionResponse(false, "You are no longer allowed to run that action."));
        _host.Push.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task AHostThatCannotConfirmFromANotification_SaysWhy_AndLeavesTheActionWaiting()
    {
        await using var host = new TestHost(services => services.Configure<AssistantPushOptions>(o =>
            o.ConfirmUnavailable = "Open the assistant to approve this."));
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var held = host.Push.Stage(Restart, Stager, expires);
        var buttons = host.Services.GetRequiredService<IPushActionStore>();
        var confirm = buttons.Mint(PushActionVerb.Confirm, held, Stager, TestBrowser.Endpoint, expires);

        var response = await host.Anonymous().PostAsync($"/push/actions/{confirm}", null);

        (await response.Content.ReadFromJsonAsync<PushActionResponse>())
            .Should().Be(new PushActionResponse(false, "Open the assistant to approve this."));
        host.Push.Holds(held).Should().BeTrue("it waits to be approved where it was staged");
        host.Push.Executed.Should().BeEmpty();

        var cancel = buttons.Mint(PushActionVerb.Cancel, held, Stager, TestBrowser.Endpoint, expires);
        (await (await host.Anonymous().PostAsync($"/push/actions/{cancel}", null))
            .Content.ReadFromJsonAsync<PushActionResponse>())
            .Should().Be(new PushActionResponse(true, "Cancelled."));
        host.Push.Holds(held).Should().BeFalse();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        condition().Should().BeTrue("the detached run should have finished");
    }
}
