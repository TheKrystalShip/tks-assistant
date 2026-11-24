using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

public class TurnTests
{
    [Fact]
    public async Task A_turn_of_an_unknown_profile_is_refused_with_profile_unknown()
    {
        await using var fx = new HarnessFixture();

        await using var stream = await fx.OpenTurnAsync("0000");

        stream.Status.Should().Be(HttpStatusCode.Conflict);
        var body = await stream.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be("profile-unknown");
    }

    [Fact]
    public async Task A_request_missing_what_a_turn_needs_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "  ", shape: r => r.Person.Subject = "");

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        var body = await stream.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.BadRequest);
        body.Problems.Should().Contain(p => p.Contains("prompt")).And.Contain(p => p.Contains("person.subject"));
    }

    [Fact]
    public async Task A_turn_opens_with_admitted_and_numbers_every_frame()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hello there.", pieces: 3));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        stream.Response.Headers.CacheControl!.NoCache.Should().BeTrue();
        stream.Response.Headers.CacheControl.NoTransform.Should().BeTrue();
        stream.Response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        stream.Response.Headers.GetValues("X-Accel-Buffering").Should().Equal("no");
        frames.First().Type.Should().Be("turn.admitted");
        frames.First().Str("turnId").Should().StartWith("t_");
        frames.Select(f => f.Seq).Should().Equal(Enumerable.Range(1, frames.Count).Select(i => (long)i));
        frames.Select(f => f.Id).Should().Equal(frames.Select(f => (long?)f.Seq));
        frames.Select(f => f.Event).Should().Equal(frames.Select(f => f.Type));
        frames.Where(f => f.Type == "text.delta").Select(f => f.Str("text")).Should().Equal("Hell", "o th", "ere.");
        var last = frames.Last();
        last.Type.Should().Be("turn.final");
        last.Str("text").Should().Be("Hello there.");
        last.Data.GetProperty("usage").GetProperty("promptTokens").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task The_same_message_id_does_not_start_a_second_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Once."));

        await using var first = await fx.OpenTurnAsync(hash, messageId: "same");
        var firstFrames = await first.ReadToEndAsync();
        await using var second = await fx.OpenTurnAsync(hash, messageId: "same");
        var secondFrames = await second.ReadToEndAsync();

        secondFrames.Select(f => f.Data.ToString()).Should().Equal(firstFrames.Select(f => f.Data.ToString()));
        fx.Scheduler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_message_id_is_known_to_its_plugin_alone()
    {
        await using var fx = new HarnessFixture();
        var kgsm = await fx.RegisterAsync(Profiles.Kgsm());
        var movies = await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" }, HarnessFixture.MoviesKey);

        await using var one = await fx.OpenTurnAsync(kgsm, messageId: "shared");
        var oneFrames = await one.ReadToEndAsync();
        await using var other = await fx.OpenTurnAsync(movies, messageId: "shared", key: HarnessFixture.MoviesKey);
        var otherFrames = await other.ReadToEndAsync();

        otherFrames.First().Str("turnId").Should().NotBe(oneFrames.First().Str("turnId"));
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_model_is_given_the_composed_prompt_the_tools_and_the_reminder()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("stop_server", ToolClasses.Write));
        var hash = await fx.RegisterAsync(profile);

        await using var stream = await fx.OpenTurnAsync(
            hash, prompt: "status?", shape: r =>
            {
                r.Context = [new ContextBlock { Name = "servers", Text = "terraria: up" }];
                r.Switches = new TurnSwitches { VoiceStyle = true };
            });
        await stream.ReadToEndAsync();

        var request = fx.Scheduler.Requests.Single();
        request.Family.Should().Be($"kgsm:{hash}");
        request.Tools!.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "get_status", "stop_server");
        request.Messages[0].Role.Should().Be(LlmRole.System);
        request.Messages[0].Content.Should().Be(
            "BASE-DEFAULT\n\n<plugin name=\"kgsm\">\nYou manage game servers.\n</plugin>");
        var user = request.Messages[^1];
        user.Role.Should().Be(LlmRole.User);
        user.Content.Should().StartWith("status?\n\n<system-reminder>");
        user.Content.Should().Contain("The current time is 2026-10-09 14:03 +00:00 (Friday).");
        user.Content.Should().Contain("The reply will be spoken aloud");
        user.Content.Should().Contain("<context name=\"servers\">\nterraria: up\n</context>");
    }

    private static async Task<string> ReminderOfAsync(
        HarnessFixture fx, string hash, string? zone = null, string? profileZone = null)
    {
        if (profileZone is not null)
        {
            using var client = fx.Client();
            (await client.PutAsJsonAsync(
                HarnessRoutes.PersonFact("user-1", "time-zone"), new PersonFactWrite { Value = profileZone },
                AgentContractsJsonContext.Default.PersonFactWrite)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.TimeZone = zone);
        await stream.ReadToEndAsync();
        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    [Fact]
    public async Task The_reminder_states_the_time_in_the_zone_the_turn_names()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var reminder = await ReminderOfAsync(fx, hash, zone: "Pacific/Auckland", profileZone: "Europe/Madrid");

        reminder.Should().Contain("The current time is 2026-10-10 03:03 +13:00 (Saturday).");
    }

    [Fact]
    public async Task The_reminder_falls_back_to_the_profiles_zone()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var reminder = await ReminderOfAsync(fx, hash, profileZone: "Europe/Madrid");

        reminder.Should().Contain("The current time is 2026-10-09 16:03 +02:00 (Friday).");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("around Girona, I think")]
    public async Task The_reminder_falls_back_to_the_host_when_no_zone_resolves(string? profileZone)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var reminder = await ReminderOfAsync(fx, hash, profileZone: profileZone);

        reminder.Should().Contain("The current time is 2026-10-09 14:03 +00:00 (Friday).");
    }

    [Fact]
    public async Task A_time_zone_the_harness_does_not_know_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.TimeZone = "Mars/Olympus");

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        var error = await stream.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        error!.Problems.Should().Contain(p => p.Contains("timeZone"));
    }

    [Fact]
    public async Task The_reminder_is_not_part_of_the_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using (var first = await fx.OpenTurnAsync(
            hash, messageId: "m1", prompt: "first", shape: r => r.Context = [new ContextBlock { Name = "servers", Text = "old state" }]))
            await first.ReadToEndAsync();
        await using (var second = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "second"))
            await second.ReadToEndAsync();

        var history = fx.Scheduler.Requests.Last().Messages;
        history.Select(m => m.Content).Should().Contain("first");
        history.Where(m => m.Content.Contains("old state")).Should().BeEmpty();
        history.Count(m => m.Content.Contains("<system-reminder>")).Should().Be(1);
    }

    [Fact]
    public async Task The_think_switch_reaches_the_model()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Switches = new TurnSwitches { Think = true });
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Single().Options!.Think.Should().BeTrue();
    }

    [Fact]
    public async Task A_model_failure_is_a_turn_error()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue((_, _) => Fail());

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var last = frames.Last();
        last.Type.Should().Be("turn.error");
        last.Str("code").Should().Be("assistant_failed");
        last.Str("message").Should().Contain("backend is down");

        static async IAsyncEnumerable<LlmStreamChunk> Fail()
        {
            await Task.CompletedTask;
            throw new InvalidOperationException("backend is down");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task Turns_on_one_conversation_run_one_at_a_time()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(firstCancelled), Steps.Say("Second."));

        await using var first = await fx.OpenTurnAsync(hash, messageId: "m1");
        var firstId = (await first.NextAsync())!.Str("turnId")!;
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2");
        (await second.NextAsync())!.Type.Should().Be("turn.admitted");

        await fx.Scheduler.WaitForRequestsAsync(1);
        await Task.Delay(200);
        fx.Scheduler.Requests.Should().HaveCount(1, "the second turn waits for the first");

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Turn(firstId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var rest = await second.ReadToEndAsync();

        rest.Last().Str("text").Should().Be("Second.");
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_conversation_refuses_turns_past_its_queue()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Harness:MaxQueuedTurnsPerConversation"] = "1",
        });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());

        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1");
        await running.NextAsync();
        await using var queued = await fx.OpenTurnAsync(hash, messageId: "m2");
        await queued.NextAsync();
        await using var refused = await fx.OpenTurnAsync(hash, messageId: "m3");

        refused.Status.Should().Be(HttpStatusCode.Conflict);
        var body = await refused.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.QueueFull);

        await using var elsewhere = await fx.OpenTurnAsync(hash, messageId: "m4", conversation: "other");
        elsewhere.Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_base_tool_runs_in_the_harness_and_is_never_sent_to_the_plugin()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status")) with
        {
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "Back up before changing anything." }],
        };
        var hash = await fx.RegisterAsync(profile);
        fx.Scheduler.Enqueue(Steps.Call(("use_skill", """{"name":"backup-guide"}""")), Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        var result = frames.Single(f => f.Type == "tool.success");
        result.Str("tool").Should().Be("use_skill");
        result.Str("text").Should().Contain("Back up before changing anything.");
        result.Long("durationMs").Should().BeGreaterThanOrEqualTo(0);
        frames.Last().Type.Should().Be("turn.final");
    }

    [Fact]
    public async Task A_refused_call_is_answered_to_the_model_and_never_reaches_the_plugin()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("stop_server", ToolClasses.Write));
        profile.Guards.PerMessageLimits = new Dictionary<string, int> { [ToolClasses.Write] = 0 };
        var hash = await fx.RegisterAsync(profile);
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"x"}""")), Steps.Say("I cannot do that."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Select(f => f.Type).Should().NotContain("tool.success");
        var refused = frames.Single(f => f.Type == "tool.failed");
        refused.Str("text").Should().Contain("Refused");
        refused.Data.GetProperty("refused").GetBoolean().Should().BeTrue();
        frames.Last().Str("text").Should().Be("I cannot do that.");
    }

    [Fact]
    public async Task A_call_that_breaks_the_tools_schema_is_answered_to_the_model_as_an_error()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"wrong":1}""")), Steps.Say("Sorry."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Single(f => f.Type == "tool.failed").Str("tool").Should().Be("get_status");
    }
}
