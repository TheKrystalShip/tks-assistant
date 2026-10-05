using System.Net;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Confirmations;
using TheKrystalShip.Agent.Service.Push;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// Which waiting actions get announced, to whom, and — mostly — which do not.
/// </summary>
/// <remarks>
/// The decision this covers spends a budget that cannot be topped up: a staged action lives minutes, so
/// announcing too eagerly interrupts somebody who is already looking at it, and announcing too late
/// produces a notification whose buttons die before it is read.
/// </remarks>
public sealed class ConfirmationPushTests
{
    private static readonly ConfirmationStager Owner = new("discord", "245717107596197888", "heisen");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"agent-push-worker-{Guid.NewGuid():N}.db");

    // The sweep never advances time — it asks the clock once, for the "you have N minutes" line.
    private readonly TimeProvider _clock = TimeProvider.System;

    private static TestAction Restart => new("restart", "Ketchup", "Ketchup");

    private (ConfirmationPushWorker<TestAction> Worker, TestPushHost Host, RecordingPushService Http,
             SqlitePushSubscriptionStore Subscriptions, SqlitePushActionStore Actions)
        Build(bool present = false, HttpStatusCode status = HttpStatusCode.Created)
    {
        var db = Options.Create(new ConversationOptions { DatabasePath = _dbPath });
        var actions = new SqlitePushActionStore(db);
        var subscriptions = new SqlitePushSubscriptionStore(db, actions);
        var host = new TestPushHost { Present = present };
        var http = new RecordingPushService(status);

        var worker = new ConfirmationPushWorker<TestAction>(
            host, subscriptions, actions, new WebPushSender(new HttpClient(http)),
            Options.Create(new AssistantPushOptions { Enabled = true, PresenceGraceSeconds = 20 }),
            _clock, NullLogger<ConfirmationPushWorker<TestAction>>.Instance);

        return (worker, host, http, subscriptions, actions);
    }

    private DateTimeOffset InFiveMinutes => _clock.GetUtcNow().AddMinutes(5);

    [Fact]
    public async Task AWaitingActionReachesTheDeviceOfThePersonItIsWaitingOn()
    {
        var (worker, host, http, subscriptions, _) = Build();
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().ContainSingle().Which.ToString().Should().Be(TestBrowser.Endpoint);
    }

    [Fact]
    public async Task SomebodyWhoIsStillAtASurfaceIsNotInterrupted()
    {
        // Every surface renders the proposal inline, so a notification would be a second copy of
        // something already on screen.
        var (worker, host, http, subscriptions, _) = Build(present: true);
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task WalkingAwayLATERStillGetsAnnounced()
    {
        // The case the whole thing exists for: present when it was staged, gone with minutes left.
        var (worker, host, http, subscriptions, _) = Build(present: true);
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);
        http.Sent.Should().BeEmpty();

        host.Present = false;
        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task AnActionIsAnnouncedOnceHoweverManyPassesRun()
    {
        var (worker, host, http, subscriptions, _) = Build();
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task AnActionThatHasALREADYExpiredIsNotAnnounced()
    {
        // A notification whose buttons are dead before it is drawn is worse than silence.
        var (worker, host, http, subscriptions, _) = Build();
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, DateTimeOffset.UtcNow.AddSeconds(-1));

        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task SomebodyWithNoRegisteredBrowserIsSimplySkipped()
    {
        var (worker, host, http, _, _) = Build();
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task AnnouncingMintsTwoHandlesBoundToTheStagedAction()
    {
        var db = Options.Create(new ConversationOptions { DatabasePath = _dbPath });
        var actions = new RecordingActions(new SqlitePushActionStore(db));
        var subscriptions = new SqlitePushSubscriptionStore(db, actions);
        var host = new TestPushHost();
        var worker = new ConfirmationPushWorker<TestAction>(
            host, subscriptions, actions, new WebPushSender(new HttpClient(new RecordingPushService(HttpStatusCode.Created))),
            Options.Create(new AssistantPushOptions()), _clock, NullLogger<ConfirmationPushWorker<TestAction>>.Instance);

        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        var expiresAt = InFiveMinutes;
        var handle = host.Stage(Restart, Owner, expiresAt);

        await worker.SweepAsync(CancellationToken.None);

        // One per button, each pointing at the staged action, for its stager, from this device, and
        // dying with the action rather than outliving it.
        actions.Minted.Select(m => m.Verb).Should().BeEquivalentTo([PushActionVerb.Confirm, PushActionVerb.Cancel]);
        actions.Minted.Should().OnlyContain(m =>
            m.ConfirmationHandle == handle && m.Stager == Owner
            && m.Endpoint == TestBrowser.Endpoint && m.Expiry == expiresAt);
    }

    private sealed class RecordingActions(IPushActionStore inner) : IPushActionStore
    {
        public List<(PushActionVerb Verb, string ConfirmationHandle, ConfirmationStager Stager, string Endpoint, DateTimeOffset Expiry)> Minted { get; } = [];

        public string Mint(PushActionVerb verb, string confirmationHandle, ConfirmationStager stager, string endpoint, DateTimeOffset expiry)
        {
            Minted.Add((verb, confirmationHandle, stager, endpoint, expiry));
            return inner.Mint(verb, confirmationHandle, stager, endpoint, expiry);
        }

        public bool TryTake(string? handle, out PushAction action) => inner.TryTake(handle, out action);

        public void VoidFor(string endpoint) => inner.VoidFor(endpoint);

        public void VoidForConfirmation(string confirmationHandle) => inner.VoidForConfirmation(confirmationHandle);
    }

    [Fact]
    public async Task AGoneSubscriptionIsRetiredRatherThanRetriedForever()
    {
        var (worker, host, _, subscriptions, _) = Build(status: HttpStatusCode.Gone);
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);

        subscriptions.For(Owner.UserId).Should().BeEmpty();
    }

    [Fact]
    public async Task ABadMinuteFromThePushServiceCostsARetryNotTheNotification()
    {
        // 503 is transient. Marking the action announced on a failed send is how a real outage turns into
        // silence nobody ever learns about.
        var (worker, host, http, subscriptions, _) = Build(status: HttpStatusCode.ServiceUnavailable);
        subscriptions.Register(Owner.UserId, TestBrowser.Subscription(), null);
        host.Stage(Restart, Owner, InFiveMinutes);

        await worker.SweepAsync(CancellationToken.None);
        await worker.SweepAsync(CancellationToken.None);

        http.Sent.Should().HaveCount(2);
        subscriptions.For(Owner.UserId).Should().ContainSingle("a 503 is not a reason to forget a device");
    }

    // --- What it reads as -----------------------------------------------------------------------

    [Fact]
    public void TheTitleNamesTheActionInTheHostsWords()
    {
        ConfirmationNotice.Title(new PushedActionWords("restart", "Ketchup", "Ketchup"))
            .Should().Be("Restart Ketchup?");
        ConfirmationNotice.Title(new PushedActionWords("back up", "romestead", "romestead"))
            .Should().Be("Back up romestead?");
    }

    [Fact]
    public void TheBodyStatesTheDeadlineBecauseItIsShortAndReal()
    {
        var now = DateTimeOffset.Parse("2026-08-12T12:00:00Z");

        ConfirmationNotice.Body(now.AddMinutes(5), now)
            .Should().Be("The assistant staged this and is waiting on you — you have about 5 minutes to decide.");
        ConfirmationNotice.Body(now.AddSeconds(30), now).Should().Contain("under a minute");
        ConfirmationNotice.Body(now.AddSeconds(-1), now).Should().Be("This has expired.");
    }

    [Fact]
    public void ThePayloadCarriesBothHandlesAndTagsByTheActionItIsAbout()
    {
        var now = _clock.GetUtcNow();
        var json = System.Text.Encoding.UTF8.GetString(ConfirmationNotice.Payload(
            "conf-1", new PushedActionWords("restart", "Ketchup", "Ketchup"), now.AddMinutes(5),
            "confirm-handle", "cancel-handle", "host-confirmation", now));

        json.Should().StartWith("{\"kind\":\"confirmation\",\"title\":\"Restart Ketchup?\"");
        json.Should().Contain("\"confirm\":\"confirm-handle\"");
        json.Should().Contain("\"cancel\":\"cancel-handle\"");
        // A second notification about the same action replaces the first rather than stacking.
        json.Should().Contain("\"tag\":\"host-confirmation:conf-1\"");
    }

    [Fact]
    public void TheVerdictCarriesNoHandles_AndReplacesTheQuestion()
    {
        var json = System.Text.Encoding.UTF8.GetString(
            ConfirmationNotice.OutcomePayload("Restart Ketchup — done", "It ran.", "conf-1", "host-confirmation"));

        json.Should().Be(
            "{\"kind\":\"outcome\",\"title\":\"Restart Ketchup \\u2014 done\",\"body\":\"It ran.\",\"tag\":\"host-confirmation:conf-1\"}");
    }
}
