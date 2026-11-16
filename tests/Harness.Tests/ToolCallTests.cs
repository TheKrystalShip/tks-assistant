using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

public class ToolCallTests
{
    private static async Task<(string TurnId, Frame Called)> OpenAtCallAsync(SseStream stream)
    {
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        return (before.First().Str("turnId")!, called);
    }

    [Fact]
    public async Task A_tool_call_goes_to_the_plugin_and_its_answer_reaches_the_model()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"terraria"}""")),
            Steps.Say("Terraria is running."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "status?");
        var (turnId, called) = await OpenAtCallAsync(stream);

        called.Str("tool").Should().Be("get_status");
        called.Data.GetProperty("arguments").GetProperty("name").GetString().Should().Be("terraria");
        var callId = called.Str("callId")!;
        var answer = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running, 2 players" });
        answer.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Type).Should().Equal("tool.success", "text.delta", "step.ended", "turn.final");
        var success = rest[0];
        success.Str("callId").Should().Be(callId);
        success.Str("tool").Should().Be("get_status");
        success.Str("text").Should().Be("running, 2 players");
        success.Long("durationMs").Should().BeGreaterThanOrEqualTo(0);
        rest.Last().Str("text").Should().Be("Terraria is running.");

        fx.Scheduler.Requests.Should().HaveCount(2);
        var second = fx.Scheduler.Requests.Last().Messages;
        second.Should().Contain(m => m.Role == LlmRole.Tool && m.Content == "running, 2 players" && m.ToolCallId == callId);
    }

    [Fact]
    public async Task A_tool_that_keeps_failing_draws_the_loop_guards_warning_and_the_turn_goes_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("fetch_url", """{"url":"http://127.0.0.1:9/a"}""")),
            Steps.Call(("fetch_url", """{"url":"http://127.0.0.1:9/b"}""")),
            Steps.Call(("fetch_url", """{"url":"http://127.0.0.1:9/c"}""")),
            Steps.Say("I could not read that page; it is on a private address."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Count(f => f.Type == "tool.failed").Should().Be(3);
        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(4);
        requests[3].Tools.Should().NotBeNullOrEmpty("a turn without a step limit keeps its tools");
        requests[3].Messages.Last(m => m.Role == LlmRole.Tool).Content.Should()
            .Contain("same_tool_failure_warning; count=3; fetch_url has failed 3 times this turn.");
        frames.Last().Str("text").Should().Be("I could not read that page; it is on a private address.");
    }

    [Fact]
    public async Task A_profiles_step_limit_ends_the_turn_with_a_step_that_keeps_its_tools_with_tools_disabled()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Steps = 2 });
        fx.Scheduler.Enqueue(
            Steps.Call(("fetch_url", """{"url":"http://127.0.0.1:9/a"}""")),
            Steps.Say("I stopped at the limit."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(2);
        requests[0].Options?.ToolChoice.Should().BeNull();
        requests[1].Tools.Should().NotBeNullOrEmpty();
        requests[1].Options!.ToolChoice.Should().Be("none");
        requests[1].Messages.Last(m => m.Role == LlmRole.User).Content.Should().StartWith("CRITICAL - MAXIMUM STEPS REACHED");
        frames.Last().Str("text").Should().Be("I stopped at the limit.");
    }

    [Fact]
    public async Task The_card_and_the_plugins_own_duration_pass_through()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        var card = System.Text.Json.JsonDocument.Parse("""{"kind":"server","players":2}""").RootElement.Clone();
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "up", Card = card, DurationMs = 1234 });

        var success = (await stream.UntilAsync(FrameTypes.ToolSuccess)).Found;
        success.Long("durationMs").Should().Be(1234);
        success.Data.GetProperty("card").GetProperty("players").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_result_marked_as_an_error_is_a_failed_call()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("It failed."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "Error: no such server", IsError = true });

        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Type).Should().Contain("tool.failed").And.NotContain("tool.success");
        rest.Single(f => f.Type == "tool.failed").Str("text").Should().Be("Failed: nothing was done.\nError: no such server");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(
            m => m.Role == LlmRole.Tool && m.Content == "Failed: nothing was done.\nError: no such server");
    }

    [Fact]
    public async Task A_plain_success_is_given_to_the_model_as_the_tool_wrote_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "running" });
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.Tool && m.Content == "running");
    }

    [Fact]
    public void A_result_leads_with_the_line_of_its_outcome_class()
    {
        var proposal = new TheKrystalShip.Llm.Models.PendingConfirmation("h", "stop", "Ketchup", "Ketchup", "Stop it.", DateTimeOffset.MaxValue);

        ToolHeadline.Lead("running", false, null).Should().Be("running");
        ToolHeadline.Lead("no such server", true, null).Should().Be("Failed: nothing was done.\nno such server");
        ToolHeadline.Lead("Stop it.", false, proposal)
            .Should().Be("Proposed: waiting for the person to confirm; nothing has run yet.\nStop it.");
        ToolHeadline.Lead("Set it.", false, proposal with { Kind = ConfirmationKinds.Edit })
            .Should().Be("Edit prepared: not written until the person keeps it.\nSet it.");
        ToolHeadline.Lead("Started it.", false, proposal with { Kind = ConfirmationKinds.Change })
            .Should().Be("Done: the person can undo it.\nStarted it.");
    }

    [Fact]
    public async Task Progress_resets_the_calls_timeout()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Harness:DefaultToolTimeout"] = "00:00:00.7",
        });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("Finished."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        var callId = called.Str("callId")!;

        // Three reports, each inside the timeout, spanning well past one timeout in all.
        for (var step = 1; step <= 3; step++)
        {
            await Task.Delay(400);
            (await fx.PostProgressAsync(turnId, callId, $"step {step}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "done" })).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Where(f => f.Type == "tool.progress").Select(f => f.Str("text")).Should().Equal("step 1", "step 2", "step 3");
        rest.Should().ContainSingle(f => f.Type == "tool.success");
        rest.Last().Str("text").Should().Be("Finished.");
    }

    [Fact]
    public async Task A_call_nobody_answers_gives_the_model_an_error_and_is_closed()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status", timeoutSeconds: 1)));
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("It did not respond."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        var callId = called.Str("callId")!;

        var rest = await stream.ReadToEndAsync();

        var failed = rest.Single(f => f.Type == "tool.failed");
        failed.Str("text").Should().Contain("did not answer within 1 seconds");
        failed.Long("durationMs").Should().BeGreaterThanOrEqualTo(900);
        rest.Last().Str("text").Should().Be("It did not respond.");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(
            m => m.Role == LlmRole.Tool && m.Content.Contains("did not answer"));

        var late = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "too late" });
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await late.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.CallClosed);
    }

    [Fact]
    public async Task A_second_answer_to_a_call_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        var callId = called.Str("callId")!;

        (await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "first" })).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "second" })).StatusCode
            .Should().Be(HttpStatusCode.Conflict);
        (await fx.PostProgressAsync(turnId, callId, "late")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await stream.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.Tool && m.Content == "first");
    }

    [Fact]
    public async Task Answers_to_what_does_not_exist_are_not_found()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" }, HarnessFixture.MoviesKey);
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        var callId = called.Str("callId")!;

        (await fx.PostResultAsync(turnId, "tc_99", new ToolResultPost())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await fx.PostResultAsync("t_nope", callId, new ToolResultPost())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        // Another plugin's key finds no such turn, and cannot answer for it.
        (await fx.PostResultAsync(turnId, callId, new ToolResultPost(), HarnessFixture.MoviesKey)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);

        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "ok" });
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task Pending_lists_the_calls_a_turn_waits_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status", timeoutSeconds: 30)));
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"a"}"""), ("get_status", """{"name":"b"}""")),
            Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (first, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var second = (await stream.UntilAsync(FrameTypes.ToolCalled)).Found;

        var pending = await fx.PendingAsync(turnId);

        pending.Calls.Select(c => c.CallId).Should().BeEquivalentTo([first.Str("callId"), second.Str("callId")]);
        pending.Calls.Should().OnlyContain(c => c.Tool == "get_status" && c.SecondsRemaining > 0 && c.SecondsRemaining <= 30);
        pending.Calls.Select(c => c.Arguments.GetProperty("name").GetString()).Should().BeEquivalentTo(["a", "b"]);

        await fx.PostResultAsync(turnId, first.Str("callId")!, new ToolResultPost { Text = "one" });
        (await fx.PendingAsync(turnId)).Calls.Select(c => c.CallId).Should().Equal(second.Str("callId"));

        await fx.PostResultAsync(turnId, second.Str("callId")!, new ToolResultPost { Text = "two" });
        await stream.ReadToEndAsync();
        (await fx.PendingAsync(turnId)).Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_round_whose_every_result_terminates_ends_the_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"a"}""")), Steps.Say("never said"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (turnId, called) = await OpenAtCallAsync(stream);
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "rendered", Terminate = true });

        var rest = await stream.ReadToEndAsync();

        rest.Select(f => f.Type).Should().Equal("tool.success", "turn.final");
        rest.Last().Str("text").Should().BeEmpty();
        fx.Scheduler.Requests.Should().HaveCount(1, "the model is not asked again");
    }

    [Fact]
    public async Task One_result_that_does_not_terminate_keeps_the_turn_going()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"a"}"""), ("get_status", """{"name":"b"}""")),
            Steps.Say("Both done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (first, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var second = (await stream.UntilAsync(FrameTypes.ToolCalled)).Found;
        await fx.PostResultAsync(turnId, first.Str("callId")!, new ToolResultPost { Text = "a", Terminate = true });
        await fx.PostResultAsync(turnId, second.Str("callId")!, new ToolResultPost { Text = "b" });

        var rest = await stream.ReadToEndAsync();

        rest.Last().Str("text").Should().Be("Both done.");
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_terminated_turn_is_part_of_the_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"a"}""")), Steps.Say("Next answer."));

        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "show it"))
        {
            var (turnId, called) = await OpenAtCallAsync(first);
            await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "shown", Terminate = true });
            await first.ReadToEndAsync();
        }

        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and now");
        await second.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content == "show it");
    }
}
