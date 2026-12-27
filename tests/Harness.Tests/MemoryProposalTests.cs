using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The day a reading of a shared picture finds: proposed on the entry, never written; accepted, the entry's last day with a
/// reminder the day before; declined, nothing. The clock stands at 2026-10-09 14:03 UTC, 16:03 in the person's zone.
/// </summary>
public class MemoryProposalTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    // A PNG of one pixel, enough for the upload to take it as a picture.
    private static readonly byte[] Picture =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 3, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 0, 0, 0, 0,
        0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0,
    ];

    // A person in Madrid (UTC+2 in October) with a shared picture the model reads as <paramref name="reading"/>.
    private static async Task<(HarnessFixture Fx, MemoryEntry Read)> ReadAsync(string reading)
    {
        var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        (await client.PutAsJsonAsync(HarnessRoutes.PersonFact(Una, "time-zone"), new PersonFactWrite { Value = "Europe/Madrid" }, Json.PersonFactWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var uploaded = await client.PostAsync($"/people/{Una}/attachments?name=pass.png", new ByteArrayContent(Picture));
        var upload = (await uploaded.Content.ReadFromJsonAsync(Json.AttachmentInfo))!.Id;
        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "pass"),
            new MemoryWrite { Summary = "Picture from Gallery", Always = false, Attachments = [upload] },
            Json.MemoryWrite)).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Scheduler.Enqueue(Steps.Say(reading));
        var read = await client.PostAsync(HarnessRoutes.Memory(Una, "pass") + "/read", null);
        read.StatusCode.Should().Be(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
        return (fx, (await read.Content.ReadFromJsonAsync(Json.MemoryEntry))!);
    }

    private static async Task<HttpResponseMessage> AnswerAsync(HarnessFixture fx, bool accept, string key = "pass", string? day = null)
    {
        using var client = fx.Client();
        return await client.PostAsJsonAsync(
            HarnessRoutes.MemoryProposal(Una, key), new MemoryProposalAnswer { Accept = accept, Day = day }, Json.MemoryProposalAnswer);
    }

    private static async Task<MemoryEntry> EntryAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Memories(Una), Json.MemoryList))!.Memories.Single();
    }

    private static async Task<IReadOnlyList<Notice>> DueAsync(HarnessFixture fx)
    {
        fx.Services.GetRequiredService<NoticeBook>().PublishDue(fx.Clock.GetUtcNow());
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), Json.NoticeList))!.Notices;
    }

    [Theory]
    [InlineData("A\nIt is: a boarding pass.\nDay: 2026-12-14", "A", "a boarding pass", "2026-12-14")]
    [InlineData("A\nIt is: a boarding pass.\nday: 2026-12-14.", "A", "a boarding pass", "2026-12-14")]
    [InlineData("A\nIt is: a chat.\nDay:", "A", "a chat", null)]
    [InlineData("A\nIt is: a ticket.\nDay: 14 de diciembre", "A", "a ticket", null)]
    [InlineData("A\nIt is: a ticket.\nDay: 2026-02-30", "A", "a ticket", null)]
    [InlineData("Day: 2026-12-14\nA\nIt is: a timetable.", "Day: 2026-12-14\nA", "a timetable", null)]
    [InlineData("A\nB\nDay: 2026-12-14", "A\nB", null, "2026-12-14")]
    public void A_reading_gives_the_day_from_its_last_line_only_when_that_line_holds_a_date(string answer, string body, string? what, string? day)
    {
        var (gotBody, gotWhat, gotDay) = Person.MemoryReading.Split(answer);
        gotBody.Should().Be(body);
        gotWhat.Should().Be(what);
        gotDay.Should().Be(day is null ? null : DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_reading_that_finds_a_day_ahead_proposes_it_and_asks_with_the_persons_today()
    {
        var (fx, read) = await ReadAsync("Vuelo IB3267\nFecha: 20 de octubre\nIt is: a boarding pass.\nDay: 2026-10-20");
        await using var _ = fx;

        read.Body.Should().Be("Vuelo IB3267\nFecha: 20 de octubre");
        read.Summary.Should().Be("a boarding pass");
        read.ProposedDay.Should().Be("2026-10-20");
        read.Until.Should().BeNull("a proposal is never a write");
        fx.Scheduler.Requests.Select(r => r.Messages.Last(m => m.Role == LlmRole.User).Content).Should().ContainSingle(c => c.StartsWith("Transcribe"))
            .Which.Should().Contain("today, 2026-10-09.");
        (await EntryAsync(fx)).ProposedDay.Should().Be("2026-10-20");
    }

    [Theory]
    [InlineData("2026-10-08")]
    [InlineData("1980-01-01")]
    public async Task A_day_before_today_in_the_persons_zone_proposes_nothing(string day)
    {
        var (fx, read) = await ReadAsync($"Ticket\nIt is: a receipt.\nDay: {day}");
        await using var _ = fx;

        read.ProposedDay.Should().BeNull();
        read.Body.Should().Be("Ticket");
    }

    [Fact]
    public async Task Accepting_keeps_the_entry_until_the_day_and_reminds_the_person_the_evening_before()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;

        var answered = await AnswerAsync(fx, accept: true);

        answered.StatusCode.Should().Be(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());
        var entry = (await answered.Content.ReadFromJsonAsync(Json.MemoryEntry))!;
        (entry.Until, entry.ProposedDay).Should().Be(("2026-10-20", null));
        (await EntryAsync(fx)).Until.Should().Be("2026-10-20");
        (await DueAsync(fx)).Should().BeEmpty("the reminder falls due the day before");

        // 2026-10-19 18:00 in Madrid is 16:00 UTC.
        fx.Clock.Advance(new DateTimeOffset(2026, 10, 19, 15, 59, 0, TimeSpan.Zero) - fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Should().BeEmpty();
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        var reminder = (await DueAsync(fx)).Should().ContainSingle().Subject;
        reminder.Kind.Should().Be(NoticeKinds.Reminder);
        reminder.Reminder.Should().BeEquivalentTo(new MemoryReminder { Key = "pass", Summary = "a booking", Day = "2026-10-20" });
        reminder.NotBefore.Should().Be(new DateTimeOffset(2026, 10, 19, 18, 0, 0, TimeSpan.FromHours(2)));
        (reminder.ConversationId, reminder.TurnId).Should().Be(("", ""));

        using var client = fx.Client();
        (await client.PutAsync(HarnessRoutes.NoticeTold(Una, reminder.Id), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DueAsync(fx)).Should().BeEmpty("a reminder told is not told again");
        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the proposal was answered");
    }

    [Fact]
    public async Task A_reminder_whose_evening_has_passed_is_due_at_once_and_a_day_of_today_has_none()
    {
        var (fx, _) = await ReadAsync("Parking\nIt is: a parking ticket.\nDay: 2026-10-10");
        await using var __ = fx;
        // 20:00 in Madrid: the evening before the day has passed.
        fx.Clock.Advance(TimeSpan.FromHours(4));

        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.OK);

        var reminder = (await DueAsync(fx)).Should().ContainSingle().Subject;
        reminder.Reminder!.Day.Should().Be("2026-10-10");
        reminder.NotBefore.Should().BeNull();

        var (today, _) = await ReadAsync("Parking\nIt is: a parking ticket.\nDay: 2026-10-09");
        await using var ___ = today;
        (await AnswerAsync(today, accept: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EntryAsync(today)).Until.Should().Be("2026-10-09");
        (await DueAsync(today)).Should().BeEmpty("the day is today: nothing is ahead to be reminded of");
    }

    [Fact]
    public async Task Accepting_another_day_keeps_the_entry_until_that_day_and_a_day_past_is_refused()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;

        (await AnswerAsync(fx, accept: true, day: "2026-10-08")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswerAsync(fx, accept: true, day: "20 October")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswerAsync(fx, accept: true, day: "2026-10-25")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await EntryAsync(fx)).Until.Should().Be("2026-10-25");
        fx.Clock.Advance(new DateTimeOffset(2026, 10, 24, 16, 0, 0, TimeSpan.Zero) - fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Should().ContainSingle().Which.Reminder!.Day.Should().Be("2026-10-25");
    }

    [Fact]
    public async Task A_last_day_the_person_writes_is_reminded_of_moved_with_it_and_settled_when_cleared()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        (await client.PutAsJsonAsync(HarnessRoutes.PersonFact(Una, "time-zone"), new PersonFactWrite { Value = "Europe/Madrid" }, Json.PersonFactWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        async Task WriteAsync(string? until) =>
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory(Una, "dentist"), new MemoryWrite { Summary = "Dentist at 10:00", Until = until }, Json.MemoryWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await WriteAsync("2026-10-15");
        await WriteAsync("2026-10-16");
        fx.Clock.Advance(new DateTimeOffset(2026, 10, 14, 16, 0, 0, TimeSpan.Zero) - fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Should().BeEmpty("the reminder moved with the day");
        fx.Clock.Advance(TimeSpan.FromDays(1));
        (await DueAsync(fx)).Should().ContainSingle().Which.Reminder!.Day.Should().Be("2026-10-16");

        await WriteAsync(null);
        (await DueAsync(fx)).Should().BeEmpty("an entry with no last day is reminded of nothing");
    }

    [Fact]
    public async Task Ending_an_entry_today_answers_its_proposal_and_settles_its_reminder()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;
        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var client = fx.Client();
        var ended = await client.PostAsync(HarnessRoutes.MemoryEnd(Una, "pass"), null);

        ended.StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await EntryAsync(fx);
        (entry.Until, entry.ProposedDay).Should().Be(("2026-10-09", null));
        fx.Clock.Advance(TimeSpan.FromDays(30));
        (await DueAsync(fx)).Should().BeEmpty("the person is done with it");
        (await client.PostAsync(HarnessRoutes.MemoryEnd(Una, "nope"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Forgetting_an_entry_takes_the_reminder_of_it_that_was_told_already()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;
        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Clock.Advance(TimeSpan.FromDays(10.5));
        using var client = fx.Client();
        (await client.PutAsync(HarnessRoutes.NoticeTold(Una, (await DueAsync(fx)).Single().Id), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Kept().Should().Be(1);

        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "pass"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Kept().Should().Be(0, "it holds the entry's line");

        long Kept()
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")};Mode=ReadOnly");
            connection.Open();
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM notices";
            return (long)count.ExecuteScalar()!;
        }
    }

    [Fact]
    public async Task Declining_leaves_the_entry_as_it_was_and_reminds_of_nothing()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;

        var answered = await AnswerAsync(fx, accept: false);

        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await EntryAsync(fx);
        (entry.Until, entry.ProposedDay, entry.Summary).Should().Be((null, null, "a booking"));
        fx.Clock.Advance(TimeSpan.FromDays(30));
        (await DueAsync(fx)).Should().BeEmpty();
    }

    [Fact]
    public async Task Forgetting_the_entry_settles_its_reminder()
    {
        var (fx, _) = await ReadAsync("Hotel\nIt is: a booking.\nDay: 2026-10-20");
        await using var __ = fx;
        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "pass"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        fx.Clock.Advance(TimeSpan.FromDays(30));
        (await DueAsync(fx)).Should().BeEmpty("the entry the reminder was of is forgotten");
    }

    [Fact]
    public async Task Only_a_standing_proposal_is_answered()
    {
        var (fx, _) = await ReadAsync("Receipt\nIt is: a receipt.");
        await using var __ = fx;

        (await AnswerAsync(fx, accept: true)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswerAsync(fx, accept: true, key: "nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await EntryAsync(fx)).Until.Should().BeNull();
    }
}
