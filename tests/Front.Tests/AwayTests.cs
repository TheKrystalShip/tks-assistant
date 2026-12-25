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

    public Task<Delivery?> SettleAsync(string person, string key, string detail, CancellationToken ct = default) => Task.FromResult<Delivery?>(null);

    public bool MarkRead(string person, string key) => false;

    public bool Forget(string person, string key) => false;

    public int ForgetAbout(string person, IReadOnlyDictionary<string, string> about) => 0;

    public int ForgetPerson(string person) => 0;
}

internal sealed class FakeOutcomes : ITurnOutcomes
{
    public TurnOutcome? Outcome { get; set; } = new("All done.\nMore on a second line.", null);

    public Task<TurnOutcome?> ReadAsync(string agent, string subject, string turnId, CancellationToken cancellationToken) =>
        Task.FromResult(Outcome);
}

public class AwayTests
{
    private static (FrontFixture Fx, FakeNotifier Notifier, FakeOutcomes Outcomes) Start(
        IReadOnlyDictionary<string, string?>? settings = null, FakeHarness? harness = null)
    {
        var notifier = new FakeNotifier();
        var outcomes = new FakeOutcomes();
        var fx = new FrontFixture(settings, builder =>
        {
            builder.Services.RemoveAll<INotifier>();
            builder.Services.AddSingleton<INotifier>(notifier);
            builder.Services.RemoveAll<ITurnOutcomes>();
            builder.Services.AddSingleton<ITurnOutcomes>(outcomes);
        }, harness);
        return (fx, notifier, outcomes);
    }

    // The harness owes una an ask, made now.
    private static Notice AskNotice(FrontFixture fx, string requestId = "r1", string turnId = "t1", bool buttons = true) => new()
    {
        Id = requestId,
        Agent = "galley",
        Subject = "una",
        Kind = NoticeKinds.Ask,
        ConversationId = "c1",
        TurnId = turnId,
        CreatedAt = fx.Clock.GetUtcNow(),
        Request = new PermissionRequest { RequestId = requestId, CallId = "call", Tool = "restart", Title = "Restart Valheim.", Summary = "Players are online", Notification = buttons },
    };

    private static Notice EndNotice(FrontFixture fx, string turnId = "t9", string outcome = TurnEndOutcomes.Ok) => new()
    {
        Id = turnId,
        Agent = "galley",
        Subject = "una",
        Kind = NoticeKinds.TurnEnded,
        ConversationId = "c1",
        TurnId = turnId,
        Outcome = outcome,
        CreatedAt = fx.Clock.GetUtcNow(),
    };

    private static Away AwayOf(FrontFixture fx) => fx.Services.GetRequiredService<Away>();

    private static NoticeDueEvent Due(Notice notice) =>
        new() { NoticeId = notice.Id, Kind = notice.Kind, ConversationId = notice.ConversationId, TurnId = notice.TurnId };

    [Fact]
    public async Task An_ask_waiting_on_a_person_who_has_left_is_told_once_with_allow_and_reject_and_recorded()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);

        await away.HandleAsync("galley", "una", Due(ask), CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);

        var (person, draft) = notifier.Told.Should().ContainSingle().Subject;
        person.Should().Be("una");
        (draft.Kind, draft.Key, draft.Text, draft.Detail).Should().Be(("proposal", "permission:r1", "Restart Valheim?", "Waiting on you · Players are online"));
        draft.Url.Should().Be("https://galley.test/chat?c=c1");
        draft.Data!["agent"]!.GetValue<string>().Should().Be("galley");
        draft.Data["conversationId"]!.GetValue<string>().Should().Be("c1");
        draft.Buttons!.Select(b => (b.Title, b.Name, b.Argument)).Should().Equal(
            ("Allow once", "once", "galley|t1|r1"), ("Reject", "reject", "galley|t1|r1"));
        fx.Harness.Told.Should().Equal("r1");
    }

    [Fact]
    public async Task An_ask_a_button_may_not_allow_still_offers_reject()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var ask = AskNotice(fx, buttons: false);
        fx.Harness.Owe(ask);

        fx.Clock.Advance(TimeSpan.FromSeconds(6));
        await AwayOf(fx).HandleAsync("galley", "una", Due(ask), CancellationToken.None);

        var (_, draft) = notifier.Told.Should().ContainSingle().Subject;
        draft.Buttons!.Select(b => b.Name).Should().Equal("reject");
    }

    [Fact]
    public async Task A_front_that_starts_tells_what_the_harness_still_owes_and_asks_nothing_of_its_own_memory()
    {
        var harness = new FakeHarness();
        var (first, firstNotifier, _) = Start(harness: harness);
        var ask = AskNotice(first);
        var ended = EndNotice(first);
        harness.Owe(ask);
        harness.Owe(ended);
        await first.DisposeAsync();
        first.Clock.Advance(TimeSpan.FromHours(1));

        // The new front has seen nothing: it follows the person, and what is owed is read from the harness.
        var (second, notifier, _) = Start(harness: harness);
        await using var _ = second;
        second.Clock.Advance(TimeSpan.FromHours(1));
        await AwayOf(second).FollowingAsync("galley", "una", CancellationToken.None);

        firstNotifier.Told.Should().BeEmpty();
        notifier.Told.Select(t => t.Draft.Key).Should().Equal("permission:r1", "turn:t9");
        harness.Told.Should().BeEquivalentTo("r1", "t9");
    }

    [Fact]
    public async Task A_notice_told_but_not_recorded_is_told_again_until_it_is_recorded()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);
        fx.Harness.RefuseTold = true;
        fx.Clock.Advance(TimeSpan.FromSeconds(6));

        await away.HandleAsync("galley", "una", Due(ask), CancellationToken.None);
        fx.Harness.Told.Should().BeEmpty();
        fx.Harness.RefuseTold = false;
        await away.SweepAsync(CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);

        notifier.Told.Should().HaveCount(2, "the first telling was never recorded");
        fx.Harness.Told.Should().Equal("r1");
    }

    [Fact]
    public async Task A_notice_settled_before_it_is_told_is_never_told()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);

        fx.Harness.Settle("r1");
        await away.HandleAsync("galley", "una", Due(ask), CancellationToken.None);
        await away.SweepAsync(CancellationToken.None);

        notifier.Told.Should().BeEmpty();
        fx.Harness.Told.Should().BeEmpty();
    }

    [Fact]
    public async Task A_notice_due_while_its_person_is_at_the_chat_is_recorded_told_and_never_pushed_later()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);
        var presence = fx.Services.GetRequiredService<PresenceBook>();
        var ask = AskNotice(fx);
        var ended = EndNotice(fx);
        fx.Harness.Owe(ask);
        fx.Harness.Owe(ended);

        var open = presence.Enter("galley", "una");
        await away.HandleAsync("galley", "una", Due(ask), CancellationToken.None);
        notifier.Told.Should().BeEmpty();
        fx.Harness.Told.Should().BeEquivalentTo("r1", "t9");

        // Closing the stream is leaving; what they saw is not pushed to them after.
        open.Dispose();
        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        await away.SweepAsync(CancellationToken.None);
        await away.FollowingAsync("galley", "una", CancellationToken.None);
        notifier.Told.Should().BeEmpty();
    }

    [Fact]
    public async Task A_person_who_has_just_left_still_counts_as_present_for_the_grace()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var presence = fx.Services.GetRequiredService<PresenceBook>();
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);
        presence.Enter("galley", "una").Dispose();

        fx.Clock.Advance(TimeSpan.FromSeconds(19));
        await AwayOf(fx).HandleAsync("galley", "una", Due(ask), CancellationToken.None);

        notifier.Told.Should().BeEmpty();
        fx.Harness.Told.Should().Equal("r1");
    }

    [Fact]
    public async Task Being_present_at_another_agent_is_not_being_present_for_this_ask()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        using var elsewhere = fx.Services.GetRequiredService<PresenceBook>().Enter("kgsm", "una");
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);

        await AwayOf(fx).HandleAsync("galley", "una", Due(ask), CancellationToken.None);

        notifier.Told.Should().ContainSingle();
    }

    [Fact]
    public async Task A_person_the_harness_owes_nothing_is_told_nothing()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;

        // The harness answers the notices that are due; a person owed nothing is told nothing.
        fx.Clock.Advance(TimeSpan.FromHours(8));
        await AwayOf(fx).FollowingAsync("galley", "una", CancellationToken.None);

        notifier.Told.Should().BeEmpty();
        fx.Harness.Calls.Should().Contain(c => c.PathOnly == "/people/una/notices" && c.Agent == "galley");
    }

    [Fact]
    public async Task An_ask_answered_after_it_was_told_is_rewritten_with_how_it_ended()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var away = AwayOf(fx);

        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "a", Reply = "once", TurnId = "t1" }, CancellationToken.None);
        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "b", Reply = "always", TurnId = "t1", Source = "Galley" }, CancellationToken.None);
        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "c", Reply = "once", Source = AnswerSources.Notification }, CancellationToken.None);
        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "d", Reply = "reject", Source = AnswerSources.Notification }, CancellationToken.None);
        await away.HandleAsync("galley", "una", new PermissionRepliedFrame { RequestId = "e", Reply = "reject", Lapsed = true }, CancellationToken.None);

        notifier.Updated.Select(u => (u.Key, u.Change.Detail, u.Change.Push)).Should().Equal(
            ("permission:a", "Allowed", false),
            ("permission:b", "Always allowed", false),
            ("permission:c", "Allowed from the notification", false),
            ("permission:d", "Rejected from the notification", false),
            ("permission:e", "Ended before you answered", false));
    }

    [Fact]
    public async Task A_turn_that_ended_while_its_person_was_away_is_told_with_its_reply_s_first_line()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var ended = EndNotice(fx);
        fx.Harness.Owe(ended);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));

        await AwayOf(fx).HandleAsync("galley", "una", Due(ended), CancellationToken.None);

        var (person, draft) = notifier.Told.Should().ContainSingle().Subject;
        (person, draft.Kind, draft.Key, draft.Text, draft.Detail).Should().Be(("una", "finished", "turn:t9", "All done.", "Done while you were away"));
        draft.Url.Should().Be("https://galley.test/chat?c=c1");
        fx.Harness.Told.Should().Equal("t9");
    }

    [Fact]
    public async Task A_failed_turn_says_it_stopped_and_why()
    {
        var (fx, notifier, outcomes) = Start();
        await using var _ = fx;
        outcomes.Outcome = new TurnOutcome(null, "The model could not be reached.");
        var ended = EndNotice(fx, outcome: TurnEndOutcomes.Error);
        fx.Harness.Owe(ended);
        fx.Clock.Advance(TimeSpan.FromSeconds(6));

        await AwayOf(fx).HandleAsync("galley", "una", Due(ended), CancellationToken.None);

        var draft = notifier.Told.Should().ContainSingle().Subject.Draft;
        (draft.Text, draft.Detail).Should().Be(("The assistant stopped before it finished", "The model could not be reached."));
    }

    [Fact]
    public async Task With_no_data_directory_nothing_is_told()
    {
        var (fx, notifier, _) = Start(new Dictionary<string, string?> { ["Front:DataDirectory"] = "" });
        await using var _ = fx;
        var ask = AskNotice(fx);
        fx.Harness.Owe(ask);

        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        await AwayOf(fx).HandleAsync("galley", "una", Due(ask), CancellationToken.None);
        await AwayOf(fx).SweepAsync(CancellationToken.None);

        notifier.Told.Should().BeEmpty();
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.EndsWith("/notices"));
    }

    // The harness owes una a reminder of the cinema ticket, due now.
    private static Notice ReminderNotice(FrontFixture fx) => new()
    {
        Id = "reminder_1",
        Agent = "galley",
        Subject = "una",
        Kind = NoticeKinds.Reminder,
        CreatedAt = fx.Clock.GetUtcNow(),
        Reminder = new MemoryReminder { Key = "ticket", Summary = "Cinema ticket: Dune Part Three, 20:30.", Day = "2026-12-14" },
    };

    [Fact]
    public async Task A_reminder_is_told_present_or_not_with_its_day_in_words_opening_the_entry_with_done_with_it()
    {
        var (fx, notifier, _) = Start();
        await using var _ = fx;
        var reminder = ReminderNotice(fx);
        fx.Harness.Owe(reminder);
        using var present = fx.Services.GetRequiredService<PresenceBook>().Enter("galley", "una");

        await AwayOf(fx).HandleAsync("galley", "una", Due(reminder), CancellationToken.None);

        var (person, draft) = notifier.Told.Should().ContainSingle().Subject;
        person.Should().Be("una");
        (draft.Kind, draft.Key, draft.Text, draft.Detail).Should().Be(
            ("reminder", "reminder:reminder_1", "Tomorrow: Cinema ticket: Dune Part Three, 20:30", "Monday 14 December"));
        draft.Url.Should().Be("https://galley.test/?memory=ticket");
        draft.Buttons!.Select(b => (b.Title, b.Name, b.Argument)).Should().Equal(("Done with it", "end", "galley|ticket"));
        fx.Harness.Told.Should().Equal("reminder_1");
    }

    [Fact]
    public async Task Done_with_it_ends_the_entry_at_the_harness_as_the_person_and_a_gone_entry_is_handled()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        fx.Harness.Answer("POST", "/people/una/memories/ticket/end", 200, "{}");
        fx.Harness.Answer("POST", "/people/una/memories/gone/end", 404, """{"error":"not-found"}""");
        var actions = fx.Services.GetRequiredService<INotificationActionHandler>();

        (await actions.RedeemAsync("una", "end", "galley|ticket", CancellationToken.None)).Ok.Should().BeTrue();
        (await actions.RedeemAsync("una", "end", "galley|gone", CancellationToken.None)).Ok.Should().BeFalse();
        (await actions.RedeemAsync("una", "end", "garbled", CancellationToken.None)).Ok.Should().BeFalse();
        fx.Harness.Calls.Where(c => c.PathOnly.EndsWith("/end")).Select(c => (c.Agent, c.PathOnly)).Should().Equal(
            ("galley", "/people/una/memories/ticket/end"), ("galley", "/people/una/memories/gone/end"));
    }

    [Fact]
    public async Task A_button_answers_the_ask_at_the_harness_as_the_person_and_says_it_came_from_a_notification()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", 204, "");
        var actions = fx.Services.GetRequiredService<INotificationActionHandler>();

        var allowed = await actions.RedeemAsync("una", "once", "galley|t1|r1", CancellationToken.None);

        allowed.Ok.Should().BeTrue();
        var call = fx.Harness.Calls.Single(c => c.PathOnly == "/people/una/turns/t1/permissions/r1");
        (call.Agent, call.Authorization, call.Body).Should().Be(("galley", null, """{"reply":"once","source":"a notification"}"""));
    }

    [Fact]
    public async Task A_button_for_an_ask_the_harness_refuses_is_handled_and_a_garbled_one_is_refused_outright()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", 409, """{"error":"permission-replied"}""");
        var actions = fx.Services.GetRequiredService<INotificationActionHandler>();

        (await actions.RedeemAsync("una", "reject", "galley|t1|r1", CancellationToken.None)).Ok.Should().BeFalse("it was answered");
        (await actions.RedeemAsync("una", "once", "r1", CancellationToken.None)).Ok.Should().BeFalse();
        (await actions.RedeemAsync("una", "always", "galley|t1|r1", CancellationToken.None)).Ok.Should().BeFalse("a button never says always");
        fx.Harness.Calls.Count(c => c.PathOnly.Contains("/permissions/")).Should().Be(1);
    }

    [Fact]
    public async Task An_answer_from_the_chat_names_the_site_as_its_source_and_a_second_answer_is_refused()
    {
        var (fx, _, _) = Start();
        await using var _ = fx;
        var answered = false;
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", _ =>
        {
            var was = answered;
            answered = true;
            return was
                ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"error":"permission-replied"}""") }
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        (await client.PostAsync("/turns/t1/permissions/r1", RelayTests.Json("""{"reply":"once"}"""))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/turns/t1/permissions/r1", RelayTests.Json("""{"reply":"reject"}"""))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        fx.Harness.Calls.First(c => c.PathOnly == "/people/una/turns/t1/permissions/r1").Body.Should().Be("""{"reply":"once","source":"Galley Site"}""");
    }
}

public class SiteSourceTests
{
    [Fact]
    public async Task A_site_with_no_name_records_no_source()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/people/kai/turns/t1/permissions/r1", 204, "");

        var client = fx.Client(fx.Auth.Site("kai", FrontFixture.KgsmAudience));
        (await client.PostAsync("/turns/t1/permissions/r1", RelayTests.Json("""{"reply":"once"}"""))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        fx.Harness.Calls.Single(c => c.PathOnly == "/people/kai/turns/t1/permissions/r1").Body.Should().Be("""{"reply":"once"}""");
    }
}
