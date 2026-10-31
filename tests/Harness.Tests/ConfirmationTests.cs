using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

public class ConfirmationTests
{
    private static readonly PluginProfile Profile = Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Profiles.Tool("stop_server", ToolClasses.Staged));

    private static PendingConfirmation Proposal(string handle = "0123456789abcdef0123456789abcdef") => new()
    {
        Handle = handle,
        Verb = "stop",
        Subject = "Ketchup",
        Target = "Ketchup",
        Summary = "Stop the Ketchup server.",
        ExpiresAt = new DateTimeOffset(2026, 10, 9, 14, 13, 0, TimeSpan.Zero),
    };

    // Opens a turn that calls stop_server and answers the call with a proposal.
    private static async Task<(SseStream Stream, string TurnId)> StageAsync(
        HarnessFixture fx, string hash, string reply, PendingConfirmation? proposal = null)
    {
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"Ketchup"}""")), Steps.Say(reply));
        var stream = await fx.OpenTurnAsync(hash, prompt: "stop it");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var answer = await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost
        {
            Text = "Proposed: stop the Ketchup server. It has not run.",
            Pending = proposal ?? Proposal(),
        });
        answer.StatusCode.Should().Be(HttpStatusCode.NoContent);
        return (stream, turnId);
    }

    private static async Task<JsonElement> HistoryAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return JsonDocument.Parse(await client.GetStringAsync($"/people/user-1/conversations/{conversation}")).RootElement.Clone();
    }

    [Fact]
    public async Task A_proposal_is_recorded_with_the_call_and_sent_as_a_frame_after_the_result()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);

        var (stream, _) = await StageAsync(fx, hash, "I've proposed stopping it. Confirm when you're ready.");
        await using var open = stream;
        var rest = await stream.ReadToEndAsync();

        rest.Select(f => f.Type).Should().ContainInOrder(FrameTypes.ToolSuccess, FrameTypes.ToolConfirmation, FrameTypes.TurnFinal);
        var frame = rest.Single(f => f.Type == FrameTypes.ToolConfirmation);
        frame.Str("tool").Should().Be("stop_server");
        var proposal = frame.Data.GetProperty("confirmation");
        proposal.GetProperty("handle").GetString().Should().Be(Proposal().Handle);
        proposal.GetProperty("verb").GetString().Should().Be("stop");
        proposal.GetProperty("subject").GetString().Should().Be("Ketchup");
        proposal.GetProperty("summary").GetString().Should().Be("Stop the Ketchup server.");
        proposal.TryGetProperty("resolution", out _).Should().BeFalse("it is waiting");

        var tool = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0];
        tool.GetProperty("confirmation").GetProperty("handle").GetString().Should().Be(Proposal().Handle);
        tool.GetProperty("confirmation").TryGetProperty("resolution", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_reply_that_says_nothing_of_the_proposal_is_given_the_note_that_it_has_not_run()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);

        var (stream, _) = await StageAsync(fx, hash, "Done, I stopped the server.");
        await using var open = stream;
        var final = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal);

        final.Str("text").Should().StartWith("Done, I stopped the server.")
            .And.Contain("Awaiting your confirmation").And.Contain("has not run yet");
        var recorded = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("final").GetString();
        recorded.Should().Be(final.Str("text"));
    }

    [Fact]
    public async Task A_reply_that_already_says_something_waits_on_the_person_is_left_as_written()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);

        var (stream, _) = await StageAsync(fx, hash, "I've proposed stopping Ketchup; confirm it to go ahead.");
        await using var open = stream;
        var final = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal);

        final.Str("text").Should().Be("I've proposed stopping Ketchup; confirm it to go ahead.");
    }

    [Fact]
    public async Task A_turn_that_proposed_nothing_gets_no_note()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using var stream = await fx.OpenTurnAsync(hash);
        (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal).Str("text").Should().Be("Hello.");
    }

    [Fact]
    public async Task The_note_is_worded_for_the_ear_when_the_reply_is_spoken()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"Ketchup"}""")), Steps.Say("Okay."));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Switches.VoiceStyle = true);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "Proposed.", Pending = Proposal() });

        var final = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal);
        final.Str("text").Should().Contain("I've proposed one action").And.NotContain("**");
    }

    [Fact]
    public async Task Only_a_staged_tool_may_propose()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;

        var refused = await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "up", Pending = Proposal() });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("get_status is not one");
        (await fx.PendingAsync(turnId)).Calls.Should().ContainSingle("the call is still waiting for a valid answer");
    }

    [Fact]
    public async Task Only_a_reversible_tool_may_make_a_change_and_only_a_change_carries_edits()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"Ketchup"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var edits = new[] { new ChangeEdit { Path = "ketchup.config.ini", Before = "a", After = "b" } };

        var change = await fx.PostResultAsync(turnId, called.Str("callId")!,
            new ToolResultPost { Text = "Stopped.", Pending = Proposal() with { Kind = ConfirmationKinds.Change } });
        var proposalWithEdits = await fx.PostResultAsync(turnId, called.Str("callId")!,
            new ToolResultPost { Text = "Proposed.", Pending = Proposal() with { Edits = edits } });

        change.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await change.Content.ReadAsStringAsync()).Should().Contain("only a reversible tool makes a change or an edit");
        proposalWithEdits.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await proposalWithEdits.Content.ReadAsStringAsync()).Should().Contain("only a change or an edit carries edits");
    }

    [Fact]
    public async Task A_failed_result_or_an_incomplete_proposal_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var callId = called.Str("callId")!;

        var failed = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "no", IsError = true, Pending = Proposal() });
        var blank = Proposal();
        blank.Handle = " ";
        var incomplete = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "x", Pending = blank });

        failed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await failed.Content.ReadAsStringAsync()).Should().Contain("proposes nothing");
        incomplete.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await incomplete.Content.ReadAsStringAsync()).Should().Contain("pending.handle");
    }

    [Fact]
    public async Task How_a_proposal_ended_is_recorded_beside_the_call_that_made_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await StageAsync(fx, hash, "I've proposed it; confirm to go ahead.");
        await using var open = stream;
        await stream.ReadToEndAsync();

        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Proposal().Handle),
            JsonContent.Create(
                new ConfirmationOutcomePost { Status = ConfirmationStatuses.Confirmed, Result = "Stopped Ketchup." },
                AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var confirmation = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation");
        var resolution = confirmation.GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("confirmed");
        resolution.GetProperty("result").GetString().Should().Be("Stopped Ketchup.");
        confirmation.GetProperty("handle").GetString().Should().Be(Proposal().Handle);
    }

    [Fact]
    public async Task A_proposal_may_end_while_the_turn_that_made_it_is_still_running()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("stop_server", """{"name":"x"}""")), Steps.Hang());

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "Proposed.", Pending = Proposal() });
        await stream.UntilAsync(FrameTypes.ToolConfirmation);

        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Proposal().Handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = ConfirmationStatuses.Declined }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, "the record of the turn does not exist yet, and the ending is read when it does");
    }

    [Fact]
    public async Task A_proposal_nobody_recorded_an_ending_for_reads_as_expired_once_its_time_has_passed()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var lapsed = Proposal();
        lapsed.ExpiresAt = new DateTimeOffset(2026, 10, 9, 13, 0, 0, TimeSpan.Zero);
        var (stream, _) = await StageAsync(fx, hash, "Confirm it to go ahead.", lapsed);
        await using var open = stream;
        await stream.ReadToEndAsync();

        var resolution = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution");

        resolution.GetProperty("status").GetString().Should().Be("expired");
        resolution.GetProperty("at").GetDateTimeOffset().Should().Be(lapsed.ExpiresAt);
        resolution.TryGetProperty("result", out _).Should().BeFalse();

        using var client = fx.Client();
        await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", lapsed.Handle),
            JsonContent.Create(
                new ConfirmationOutcomePost { Status = ConfirmationStatuses.Confirmed, Result = "Stopped." },
                AgentContractsJsonContext.Default.ConfirmationOutcomePost));
        (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution").GetProperty("status").GetString()
            .Should().Be("confirmed", "a recorded ending wins over the clock");
    }

    [Fact]
    public async Task The_latest_ending_stands()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await StageAsync(fx, hash, "Confirm it to go ahead.");
        await using var open = stream;
        await stream.ReadToEndAsync();

        using var client = fx.Client();
        foreach (var status in new[] { ConfirmationStatuses.Failed, ConfirmationStatuses.Confirmed })
            await client.PostAsync(
                HarnessRoutes.Confirmation("user-1", "c1", Proposal().Handle),
                JsonContent.Create(new ConfirmationOutcomePost { Status = status }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        var resolution = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("confirmed");
    }

    [Fact]
    public async Task An_ending_that_is_not_one_of_the_four_is_refused()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", "h"),
            JsonContent.Create(new ConfirmationOutcomePost { Status = "approved" }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("confirmed, declined, expired, failed");
    }

    [Fact]
    public async Task Recording_an_ending_does_not_bring_a_conversation_to_the_top_of_the_list()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await StageAsync(fx, hash, "Confirm it to go ahead.");
        await using var open = stream;
        await stream.ReadToEndAsync();
        using var client = fx.Client();
        var before = await client.GetStringAsync("/people/user-1/conversations");

        await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Proposal().Handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = ConfirmationStatuses.Declined }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        (await client.GetStringAsync("/people/user-1/conversations")).Should().Be(before);
    }
}
