using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A conversation's schedules (decision 0138): the model makes, lists and removes them with OpenCode's tools; one that is
/// due puts a wake in the conversation's inbox, which the plugin starts as an unattended turn, after the check the
/// schedule names; the person lists and removes them.
/// </summary>
public class ScheduleTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Profile() => Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("server_action", ToolClasses.Write));

    // A turn whose model makes a schedule with these arguments, read to its end.
    private static async Task<IReadOnlyList<Frame>> MakeAsync(HarnessFixture fx, string hash, string arguments, string messageId = "m1")
    {
        fx.Scheduler.Enqueue(Steps.LoadSkill(HarnessSkills.Cron), Steps.Call((ScheduleTools.Create, arguments)), Steps.Say("Scheduled."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: "schedule it");
        return await stream.ReadToEndAsync();
    }

    private static async Task<IReadOnlyList<ScheduleInfo>> SchedulesAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.ConversationSchedules(Una, conversation), Json.ScheduleList))!.Schedules;
    }

    private static async Task<PluginWork> WorkAsync(HarnessFixture fx)
    {
        return await fx.Services.GetRequiredService<LocalHarness>().WorkAsync("kgsm");
    }

    private static async Task<WorkCheckAnswer> CheckAsync(HarnessFixture fx, string inputId, string text, bool failed = false)
    {
        var answer = await fx.Services.GetRequiredService<LocalHarness>().CheckWorkAsync(
            "kgsm", inputId, new WorkCheckPost { Text = text, IsError = failed }, CancellationToken.None);
        answer.Refusal.Should().BeNull();
        return answer.Value!;
    }

    private static Task FireAsync(HarnessFixture fx, DateTimeOffset at) =>
        fx.Services.GetRequiredService<ScheduleBook>().FireDueAsync(at, CancellationToken.None);

    private static DateTimeOffset Now(HarnessFixture fx) => fx.Services.GetRequiredService<TimeProvider>().GetUtcNow();

    // ---- reached through the cron skill ----------------------------------------------------------

    [Fact]
    public async Task A_schedule_claimed_after_its_first_call_was_turned_away_is_sent_back_to_be_made()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        const string Morning = """{"title":"Morning check","prompt":"Check every server","when":"0 8 * * *"}""";
        fx.Scheduler.Enqueue(
            Steps.Call((ScheduleTools.Create, Morning)), Steps.Say("I have scheduled the morning check."),
            Steps.Call((ScheduleTools.Create, Morning)), Steps.Say("I have scheduled the morning check."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1", prompt: "schedule it");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Str("text").Should().EndWith("I have scheduled the morning check.");
        (await SchedulesAsync(fx)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_first_cron_create_before_the_cron_skill_is_held_back_and_runs_after_the_skill_loads()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        const string Morning = """{"title":"Morning check","prompt":"Check every server","when":"0 8 * * *"}""";
        fx.Scheduler.Enqueue(Steps.Call((ScheduleTools.Create, Morning)), Steps.Say("Not yet."));
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1", prompt: "schedule it"))
        {
            var frames = await first.ReadToEndAsync();
            frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text")
                .Should().Contain($"{ScheduleTools.Create} is a step of the cron skill");
        }

        (await SchedulesAsync(fx)).Should().BeEmpty();

        fx.Scheduler.Enqueue(Steps.LoadSkill(HarnessSkills.Cron), Steps.Call((ScheduleTools.Create, Morning)), Steps.Say("Scheduled."));
        await using var other = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2", prompt: "schedule it");
        var made = await other.ReadToEndAsync();

        made.Where(f => f.Type == FrameTypes.ToolSuccess).Select(f => f.Str("tool")).Should().Equal("skill", ScheduleTools.Create);
        made.First(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("<skill_content name=\"cron\">");
        (await SchedulesAsync(fx, "c2")).Should().ContainSingle();
    }

    [Fact]
    public async Task Past_the_share_the_schedule_tools_are_not_declared_and_run_through_tool_call_once_cron_lists_them()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Llm:Tools:DeclareDeferredShare"] = "0" });
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.LoadSkill(HarnessSkills.Cron),
            Steps.Call(("tool_call", """{"name":"cron_create","arguments":"{\"title\":\"Look\",\"prompt\":\"Look again\",\"when\":\"in 30m\"}"}""")),
            Steps.Say("Scheduled."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "look again in half an hour");
        var frames = await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name)
            .Should().NotContain(n => n.StartsWith("cron_")).And.Contain("tool_call"));
        frames.First(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("<tool name=\"cron_create\">");
        (await SchedulesAsync(fx)).Should().ContainSingle().Which.Title.Should().Be("Look");
    }

    [Fact]
    public async Task The_model_makes_a_schedule_the_person_reads_in_words_and_removes()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

        var frames = await MakeAsync(fx, hash, """{"title":"Morning check","prompt":"Check every server","when":"0 8 * * *"}""");

        var made = frames.Single(f => f.Type == FrameTypes.ToolSuccess && f.Str("tool") == ScheduleTools.Create);
        made.Data.GetProperty("card").GetProperty("when").GetString().Should().Be("Every day at 8:00 AM");
        var schedule = (await SchedulesAsync(fx)).Should().ContainSingle().Subject;
        (schedule.Title, schedule.Prompt, schedule.Kind).Should().Be(("Morning check", "Check every server", "cron"));
        schedule.NextAt.Should().BeAfter(Now(fx));
        (await follower.UntilAsync(FrameTypes.SchedulesUpdated)).Found.Str("conversationId").Should().Be("c1");

        using var client = fx.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Schedules(Una), Json.ScheduleList))!.Schedules.Should().ContainSingle();
        (await client.DeleteAsync(HarnessRoutes.ConversationSchedule(Una, "c1", schedule.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var removed = (await SchedulesAsync(fx)).Single();
        (removed.RemovedBy, removed.NextAt).Should().Be(("person", (DateTimeOffset?)null));
        (await client.DeleteAsync(HarnessRoutes.ConversationSchedule(Una, "c1", schedule.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync(HarnessRoutes.Schedules(Una), Json.ScheduleList))!.Schedules.Should().BeEmpty();
    }

    [Theory]
    [InlineData("in 2h", "once")]
    [InlineData("at 08:00", "once")]
    [InlineData("every 15m", "every")]
    [InlineData("every 1d at 08:00", "every")]
    [InlineData("Every 1 hour from 08:00", "every")]
    [InlineData("0 8 * * 1-5", "cron")]
    public async Task One_when_string_takes_each_form(string when, string kind)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());

        await MakeAsync(fx, hash, $$"""{"title":"t","prompt":"p","when":"{{when}}"}""");

        var schedule = (await SchedulesAsync(fx)).Should().ContainSingle().Subject;
        schedule.Kind.Should().Be(kind);
        schedule.NextAt.Should().BeAfter(Now(fx));
    }

    [Theory]
    [InlineData("""{"title":"t","prompt":"p"}""", "missing required property 'when'")]
    [InlineData("""{"title":"t","prompt":"p","when":"30m"}""", "when is one of")]
    [InlineData("""{"title":"t","prompt":"p","when":"at yesterday"}""", "at is a local time to come")]
    [InlineData("""{"title":"t","prompt":"p","when":"every 1d at noon"}""", "The first time is a local time")]
    [InlineData("""{"title":"t","prompt":"p","when":"every 1m"}""", "5 minutes or more")]
    [InlineData("""{"title":"t","prompt":"p","when":"* * * * *"}""", "at most every 5 minutes")]
    [InlineData("""{"title":"t","prompt":"p","when":"in 1h","if":{"tool":"server_action","matches":"x","says":"x"}}""", "not one")]
    [InlineData("""{"title":"t","prompt":"p","when":"in soon"}""", "A delay is a minute or more")]
    public async Task A_schedule_that_cannot_be_made_is_refused_in_words_the_model_reads(string arguments, string because)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());

        var frames = await MakeAsync(fx, hash, arguments);

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain(because);
        (await SchedulesAsync(fx)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_conversation_whose_tools_are_on_the_persons_device_cannot_be_scheduled()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile() with { ToolTimeout = ToolTimeouts.Interrupt });

        var frames = await MakeAsync(fx, hash, """{"title":"t","prompt":"p","when":"in 1h"}""");

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("person's device");
    }

    [Fact]
    public async Task A_due_schedule_wakes_its_conversation_with_an_unattended_turn_the_plugin_starts()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await MakeAsync(fx, hash, """{"title":"Check Ketchup","prompt":"Check Ketchup again","when":"in 30m"}""");
        var schedule = (await SchedulesAsync(fx)).Single();

        await FireAsync(fx, Now(fx).AddMinutes(29));
        (await WorkAsync(fx)).Queued.Should().BeEmpty("it is not due yet");
        await FireAsync(fx, schedule.NextAt!.Value.AddSeconds(5));

        var wake = (await WorkAsync(fx)).Queued.Should().ContainSingle().Subject;
        wake.Source.Should().BeEquivalentTo(new InputSource { Kind = InputSources.Schedule, Id = schedule.Id, Title = "Check Ketchup" });
        wake.Check.Should().BeNull();
        fx.Scheduler.Enqueue(Steps.Say("Ketchup is fine."));
        await using (var turn = await fx.OpenTurnAsync(hash, messageId: wake.MessageId, prompt: "", shape: r => r.InputId = wake.InputId))
        {
            var frames = await turn.ReadToEndAsync();
            var admitted = frames.First(f => f.Type == FrameTypes.TurnAdmitted).Data;
            admitted.GetProperty("unattended").GetBoolean().Should().BeTrue();
            admitted.GetProperty("source").GetProperty("id").GetString().Should().Be(schedule.Id);
        }

        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content.Contains("Check Ketchup again"));
        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory))!;
        var woke = history.Entries.Last().Turn!;
        (woke.Unattended, woke.Source!.Title).Should().Be((true, "Check Ketchup"));
        var after = (await SchedulesAsync(fx)).Single();
        after.NextAt.Should().BeNull("a once fires once");
        after.Runs.Should().ContainSingle().Which.Outcome.Should().Be(ScheduleOutcomes.Woke);
    }

    [Fact]
    public async Task An_until_that_matches_ends_the_schedule_without_waking_and_an_if_that_does_not_skips()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await MakeAsync(fx, hash,
            """{"title":"Watch","prompt":"Restart when empty","when":"every 15m","until":{"tool":"get_status","arguments":{"name":"sf"},"matches":"0 players","says":"Sunday Factory is empty"}}""");
        await MakeAsync(fx, hash,
            """{"title":"Report","prompt":"Report failures","when":"every 15m","if":{"tool":"get_status","matches":"failed","says":"a backup failed"}}""",
            messageId: "m2");
        var schedules = await SchedulesAsync(fx);

        await FireAsync(fx, Now(fx).AddMinutes(16));
        var wakes = (await WorkAsync(fx)).Queued;
        wakes.Should().HaveCount(1, "one wake is due per conversation at a time");
        var first = wakes.Single();
        first.Check!.Tool.Should().Be("get_status");
        var firstIsUntil = first.Source!.Id == schedules[0].Id;
        (await CheckAsync(fx, first.InputId, firstIsUntil ? "Sunday Factory: running, 0 players" : "every backup ok")).Wake.Should().BeFalse();

        var second = (await WorkAsync(fx)).Queued.Should().ContainSingle().Subject;
        (await CheckAsync(fx, second.InputId, firstIsUntil ? "every backup ok" : "Sunday Factory: running, 0 players")).Wake.Should().BeFalse();
        (await WorkAsync(fx)).Queued.Should().BeEmpty();

        var after = await SchedulesAsync(fx);
        var watch = after.Single(s => s.Title == "Watch");
        watch.NextAt.Should().BeNull("its until matched");
        watch.Runs.Last().Should().Match<ScheduleRunInfo>(r => r.Outcome == ScheduleOutcomes.Ended && r.Detail == "Sunday Factory is empty");
        var report = after.Single(s => s.Title == "Report");
        report.NextAt.Should().NotBeNull("an if that did not match leaves it standing");
        report.Runs.Last().Should().Match<ScheduleRunInfo>(r => r.Outcome == ScheduleOutcomes.Skipped && r.Detail == "every backup ok");
    }

    [Fact]
    public async Task A_schedule_due_while_nothing_could_fire_it_fires_once_late()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await MakeAsync(fx, hash, """{"title":"Tick","prompt":"Tick","when":"every 15m"}""");

        await FireAsync(fx, Now(fx).AddHours(2));

        (await WorkAsync(fx)).Queued.Should().ContainSingle();
        var tick = (await SchedulesAsync(fx)).Single();
        tick.Runs.Should().ContainSingle().Which.Outcome.Should().Be(ScheduleOutcomes.Missed);
        tick.NextAt.Should().BeAfter(Now(fx).AddHours(2), "the times it missed collapse into one wake");
    }

    [Theory]
    [InlineData("0 8 * * *", "2026-10-09T14:03:00Z", "2026-10-10T08:00:00Z")]
    [InlineData("*/15 * * * *", "2026-10-09T14:03:00Z", "2026-10-09T14:15:00Z")]
    [InlineData("30 7 * * 1-5", "2026-10-09T14:03:00Z", "2026-10-12T07:30:00Z")]
    [InlineData("0 6 * * 6", "2026-10-09T14:03:00Z", "2026-10-10T06:00:00Z")]
    public void A_cron_names_its_next_minute(string cron, string after, string next) =>
        CronExpression.Parse(cron)!.Next(DateTimeOffset.Parse(after), TimeZoneInfo.Utc).Should().Be(DateTimeOffset.Parse(next));

    [Fact]
    public void A_cron_is_read_in_the_persons_zone()
    {
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        CronExpression.Parse("0 8 * * *")!.Next(DateTimeOffset.Parse("2026-10-09T14:03:00Z"), madrid)
            .Should().Be(DateTimeOffset.Parse("2026-10-10T06:00:00Z"));
        CronExpression.Parse("61 * * * *").Should().BeNull();
        CronExpression.Parse("0 8 * *").Should().BeNull();
    }
}
