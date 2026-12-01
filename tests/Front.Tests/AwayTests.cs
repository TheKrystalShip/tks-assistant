using System.Net;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Push;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Assistant.Front.Tests;

internal sealed class FakeNotifier : INotifier
{
    public List<(string Person, NotificationDraft Draft)> Told { get; } = [];

    public List<(string Person, string Key, NotificationChange Change)> Updated { get; } = [];

    public Task<Delivery?> TellAsync(string person, NotificationDraft draft, CancellationToken ct = default)
    {
        lock (Told)
            Told.Add((person, draft));
        return Task.FromResult<Delivery?>(new Delivery(1));
    }

    public Task<Delivery?> UpdateAsync(string person, string key, NotificationChange change, CancellationToken ct = default)
    {
        lock (Updated)
            Updated.Add((person, key, change));
        return Task.FromResult<Delivery?>(new Delivery(0));
    }
}

internal sealed class FakeOutcomes : ITurnOutcomes
{
    public TurnOutcome? Outcome { get; set; } = new("All done.\nMore on a second line.", null);

    public Task<TurnOutcome?> ReadAsync(string agent, string subject, string turnId, CancellationToken cancellationToken) =>
        Task.FromResult(Outcome);
}

public class AwayTests
{
    private static (FrontFixture Fx, FakeNotifier Notifier, FakeOutcomes Outcomes) Start(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var notifier = new FakeNotifier();
        var outcomes = new FakeOutcomes();
        var fx = new FrontFixture(settings, builder =>
        {
            builder.Services.RemoveAll<INotifier>();
            builder.Services.AddSingleton<INotifier>(notifier);
            builder.Services.RemoveAll<ITurnOutcomes>();
            builder.Services.AddSingleton<ITurnOutcomes>(outcomes);
        });
        return (fx, notifier, outcomes);
    }

    private static PermissionAskedFrame Ask(string requestId = "r1", string turnId = "t1", bool buttons = true) => new()
    {
        TurnId = turnId,
        ConversationId = "c1",
        Request = new PermissionRequest { RequestId = requestId, CallId = "call", Tool = "restart", Title = "Restart Valheim.", Summary = "Players are online", Notification = buttons },
    };

    private static Away AwayOf(FrontFixture fx) => fx.Services.GetRequiredService<Away>();

    [Fact]
    public async Task An_ask_waiting_on_a_person_who_has_left_is_told_once_with_allow_and_reject()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        await away.HandleAsync("galley", "una", Ask(), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await away.SweepAsync(CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);

        var (person, draft) = notifier.Told.Should().ContainSingle().Subject;
        person.Should().Be("una");
        (draft.Kind, draft.Key, draft.Text, draft.Detail).Should().Be(("proposal", "permission:r1", "Restart Valheim?", "Waiting on you · Players are online"));
        draft.Url.Should().Be("https://galley.test/chat?c=c1");
        draft.Data!["agent"]!.GetValue<string>().Should().Be("galley");
        draft.Data["conversationId"]!.GetValue<string>().Should().Be("c1");
        draft.Buttons!.Select(b => (b.Title, b.Name, b.Argument)).Should().Equal(("Allow once", "once", "r1"), ("Reject", "reject", "r1"));
    }

    [Fact]
    public async Task An_ask_a_button_may_not_allow_still_offers_reject()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        await away.HandleAsync("galley", "una", Ask(buttons: false), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await away.SweepAsync(CancellationToken.None);

        var (_, draft) = notifier.Told.Should().ContainSingle().Subject;
        draft.Buttons!.Select(b => (b.Title, b.Name, b.Argument)).Should().Equal(("Reject", "reject", "r1"));
    }

    private static TurnEndedEvent Ended(string turnId = "t9", bool? silent = null, DateTimeOffset? notifyAfter = null) => new()
    {
        ConversationId = "c1",
        TurnId = turnId,
        Outcome = TurnEndOutcomes.Ok,
        Silent = silent,
        NotifyAfter = notifyAfter,
    };

    [Fact]
    public async Task A_run_with_nothing_to_tell_notifies_nobody()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        await away.HandleAsync("galley", "una", Ended(silent: true), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        await away.SweepAsync(CancellationToken.None);

        notifier.Told.Should().BeEmpty();
    }

    [Fact]
    public async Task An_end_held_for_quiet_hours_is_told_when_they_end_and_not_before()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var until = fx.Clock.GetUtcNow().AddHours(8);

        await away.HandleAsync("galley", "una", Ended(notifyAfter: until), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromHours(7));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Should().BeEmpty("the person's quiet hours have not ended");

        fx.Clock.Advance(TimeSpan.FromHours(1));
        await away.SweepAsync(CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);

        notifier.Told.Should().ContainSingle().Which.Draft.Key.Should().Be("turn:t9");
    }

    [Fact]
    public async Task An_ask_that_came_inside_quiet_hours_is_told_when_they_end()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var ask = Ask();
        ask.NotifyAfter = fx.Clock.GetUtcNow().AddHours(8);

        await away.HandleAsync("galley", "una", ask, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromHours(7));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Should().BeEmpty();

        fx.Clock.Advance(TimeSpan.FromHours(2));
        await away.SweepAsync(CancellationToken.None);

        notifier.Told.Should().ContainSingle().Which.Draft.Key.Should().Be("permission:r1");
    }

    [Fact]
    public async Task An_ask_whose_person_has_a_stream_open_is_left_until_they_walk_away()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var presence = fx.Services.GetRequiredService<PresenceBook>();

        await away.HandleAsync("galley", "una", Ask(), CancellationToken.None);
        var open = presence.Enter("galley", "una");
        fx.Clock.Advance(TimeSpan.FromSeconds(30));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Should().BeEmpty();

        // Closing the stream is leaving, and the grace says how long they still count as present.
        open.Dispose();
        fx.Clock.Advance(TimeSpan.FromSeconds(19));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Should().BeEmpty();

        fx.Clock.Advance(TimeSpan.FromSeconds(2));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Should().ContainSingle();
    }

    [Fact]
    public async Task Being_present_at_another_agent_is_not_being_present_for_this_ask()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        using var elsewhere = fx.Services.GetRequiredService<PresenceBook>().Enter("kgsm", "una");

        await AwayOf(fx).HandleAsync("galley", "una", Ask(), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await AwayOf(fx).SweepAsync(CancellationToken.None);

        notifier.Told.Should().ContainSingle();
    }

    [Fact]
    public async Task An_ask_answered_before_it_was_told_is_never_told_and_one_answered_after_is_rewritten()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        await away.HandleAsync("galley", "una", Ask("early"), CancellationToken.None);
        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "early", Reply = "once", TurnId = "t1" }, CancellationToken.None);
        await away.HandleAsync("galley", "una", Ask("late"), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await away.SweepAsync(CancellationToken.None);
        notifier.Told.Select(t => t.Draft.Key).Should().Equal("permission:late");

        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "late", Reply = "always", TurnId = "t1" }, CancellationToken.None);
        var (_, key, change) = notifier.Updated.Should().ContainSingle().Subject;
        (key, change.Detail, change.Push).Should().Be(("permission:late", "Always allowed", false));
    }

    [Fact]
    public async Task An_ask_that_ends_with_its_turn_is_rewritten_as_ended()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        await away.HandleAsync("galley", "una", Ask(), CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await away.SweepAsync(CancellationToken.None);

        await away.HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t1", Outcome = TurnEndOutcomes.Cancelled }, CancellationToken.None);

        notifier.Updated.Should().ContainSingle().Which.Change.Detail.Should().Be("Ended before you answered");
    }

    [Fact]
    public async Task A_turn_that_ends_while_its_person_is_away_is_told_with_its_reply_s_first_line()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;

        await AwayOf(fx).HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t9", Outcome = TurnEndOutcomes.Ok }, CancellationToken.None);

        var (person, draft) = notifier.Told.Should().ContainSingle().Subject;
        (person, draft.Kind, draft.Key, draft.Text, draft.Detail).Should().Be(("una", "finished", "turn:t9", "All done.", "Done while you were away"));
        draft.Url.Should().Be("https://galley.test/chat?c=c1");
    }

    [Fact]
    public async Task A_failed_turn_says_it_stopped_and_why()
    {
        var (fx, notifier, outcomes) = Start();
        await using var _ = fx;
        outcomes.Outcome = new TurnOutcome(null, "The model could not be reached.");

        await AwayOf(fx).HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t9", Outcome = TurnEndOutcomes.Error }, CancellationToken.None);

        var draft = notifier.Told.Should().ContainSingle().Subject.Draft;
        (draft.Text, draft.Detail).Should().Be(("The assistant stopped before it finished", "The model could not be reached."));
    }

    [Fact]
    public async Task A_turn_the_person_watched_end_or_stopped_tells_nothing()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        using (fx.Services.GetRequiredService<PresenceBook>().Enter("galley", "una"))
            await away.HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t1", Outcome = TurnEndOutcomes.Ok }, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        await away.HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t2", Outcome = TurnEndOutcomes.Cancelled }, CancellationToken.None);

        notifier.Told.Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_data_directory_nothing_is_told()
    {
        var (fx, notifier, _) = Start(new Dictionary<string, string?> { ["Front:DataDirectory"] = "" });
        await using var _ = fx;

        await AwayOf(fx).HandleAsync("galley", "una", Ask(), CancellationToken.None);
        await AwayOf(fx).HandleAsync("galley", "una", new TurnEndedEvent { ConversationId = "c1", TurnId = "t9", Outcome = TurnEndOutcomes.Ok }, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        await AwayOf(fx).SweepAsync(CancellationToken.None);

        notifier.Told.Should().BeEmpty();
    }

    [Fact]
    public async Task A_button_answers_the_ask_at_the_harness_once_and_only_for_the_person_it_waits_on()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        await AwayOf(fx).HandleAsync("galley", "una", Ask(), CancellationToken.None);
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", 204, "");
        var actions = fx.Services.GetRequiredService<INotificationActionHandler>();

        (await actions.RedeemAsync("rae", "once", "r1", CancellationToken.None)).Ok.Should().BeFalse();
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.Contains("/permissions/"));

        var allowed = await actions.RedeemAsync("una", "once", "r1", CancellationToken.None);
        allowed.Ok.Should().BeTrue();
        var call = fx.Harness.Calls.Single(c => c.PathOnly == "/people/una/turns/t1/permissions/r1");
        (call.Agent, call.Authorization, call.Body).Should().Be(("galley", "Bearer front-key", """{"reply":"once"}"""));

        (await actions.RedeemAsync("una", "reject", "r1", CancellationToken.None)).Ok.Should().BeFalse("it was answered");
    }

    [Fact]
    public async Task An_ask_a_button_may_not_allow_is_not_allowed_from_one()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        await AwayOf(fx).HandleAsync("galley", "una", Ask(buttons: false), CancellationToken.None);

        var allowed = await fx.Services.GetRequiredService<INotificationActionHandler>().RedeemAsync("una", "once", "r1", CancellationToken.None);

        allowed.Ok.Should().BeFalse();
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.Contains("/permissions/"));
    }

    [Fact]
    public async Task An_ask_answered_in_the_chat_cannot_be_answered_again_through_it()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        await AwayOf(fx).HandleAsync("galley", "una", Ask(), CancellationToken.None);
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", 204, "");
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        (await client.PostAsync("/turns/t1/permissions/r1", RelayTests.Json("""{"reply":"once"}"""))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/turns/t1/permissions/r1", RelayTests.Json("""{"reply":"reject"}"""))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
