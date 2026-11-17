using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

public class ConfirmationTests
{
    private static readonly PluginProfile Profile = Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Profiles.Tool("start_server", ToolClasses.Reversible));

    private static PendingConfirmation Change(string handle = "0123456789abcdef0123456789abcdef") => new()
    {
        Handle = handle,
        Kind = ConfirmationKinds.Change,
        Verb = "start",
        Subject = "Ketchup",
        Target = "Ketchup",
        Summary = "Started the Ketchup server.",
        ExpiresAt = DateTimeOffset.MaxValue,
    };

    // Opens a turn that calls start_server and answers the call with a change.
    private static async Task<(SseStream Stream, string TurnId)> ChangeAsync(
        HarnessFixture fx, string hash, string reply, PendingConfirmation? proposal = null)
    {
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"Ketchup"}""")), Steps.Say(reply));
        var stream = await fx.OpenTurnAsync(hash, prompt: "start it");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var answer = await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost
        {
            Text = "Started Ketchup.",
            Pending = proposal ?? Change(),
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
    public async Task A_change_is_recorded_with_the_call_and_sent_as_a_frame_after_the_result()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);

        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        var rest = await stream.ReadToEndAsync();

        rest.Select(f => f.Type).Should().ContainInOrder(FrameTypes.ToolSuccess, FrameTypes.ToolConfirmation, FrameTypes.TurnFinal);
        var frame = rest.Single(f => f.Type == FrameTypes.ToolConfirmation);
        frame.Str("tool").Should().Be("start_server");
        var proposal = frame.Data.GetProperty("confirmation");
        proposal.GetProperty("handle").GetString().Should().Be(Change().Handle);
        proposal.GetProperty("verb").GetString().Should().Be("start");
        proposal.GetProperty("kind").GetString().Should().Be("change");
        proposal.GetProperty("subject").GetString().Should().Be("Ketchup");
        proposal.GetProperty("summary").GetString().Should().Be("Started the Ketchup server.");
        proposal.TryGetProperty("resolution", out _).Should().BeFalse("it is waiting");

        var tool = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0];
        tool.GetProperty("confirmation").GetProperty("handle").GetString().Should().Be(Change().Handle);
        tool.GetProperty("confirmation").TryGetProperty("resolution", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Only_a_reversible_tool_may_make_a_change()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;

        var refused = await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "up", Pending = Change() });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("only a reversible tool makes a change, and get_status is not one");
        (await fx.PendingAsync(turnId)).Calls.Should().ContainSingle("the call is still waiting for a valid answer");
    }

    [Fact]
    public async Task A_held_entry_that_is_not_a_change_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"Ketchup"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);

        var proposal = await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!,
            new ToolResultPost { Text = "Proposed.", Pending = Change() with { Kind = "proposal" } });

        proposal.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await proposal.Content.ReadAsStringAsync()).Should().Contain("pending.kind is \\u0027change\\u0027");
    }

    [Fact]
    public async Task A_failed_result_or_an_incomplete_change_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"x"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var callId = called.Str("callId")!;

        var failed = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "no", IsError = true, Pending = Change() });
        var blank = Change();
        blank.Handle = " ";
        var incomplete = await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "x", Pending = blank });

        failed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await failed.Content.ReadAsStringAsync()).Should().Contain("made no change");
        incomplete.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await incomplete.Content.ReadAsStringAsync()).Should().Contain("pending.handle");
    }

    [Fact]
    public async Task How_a_change_ended_is_recorded_beside_the_call_that_made_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        await stream.ReadToEndAsync();

        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Change().Handle),
            JsonContent.Create(
                new ConfirmationOutcomePost { Status = ConfirmationStatuses.Undone, Result = "Stopped Ketchup." },
                AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var confirmation = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation");
        var resolution = confirmation.GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("undone");
        resolution.GetProperty("result").GetString().Should().Be("Stopped Ketchup.");
        confirmation.GetProperty("handle").GetString().Should().Be(Change().Handle);
    }

    [Fact]
    public async Task A_change_may_end_while_the_turn_that_made_it_is_still_running()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"x"}""")), Steps.Hang());

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "Proposed.", Pending = Change() });
        await stream.UntilAsync(FrameTypes.ToolConfirmation);

        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Change().Handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = ConfirmationStatuses.Kept }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, "the record of the turn does not exist yet, and the ending is read when it does");
    }

    [Fact]
    public async Task The_latest_ending_stands()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        await stream.ReadToEndAsync();

        using var client = fx.Client();
        foreach (var status in new[] { ConfirmationStatuses.Failed, ConfirmationStatuses.Undone })
            await client.PostAsync(
                HarnessRoutes.Confirmation("user-1", "c1", Change().Handle),
                JsonContent.Create(new ConfirmationOutcomePost { Status = status }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        var resolution = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("undone");
    }

    [Fact]
    public async Task An_ending_that_is_not_one_of_the_three_is_refused()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", "h"),
            JsonContent.Create(new ConfirmationOutcomePost { Status = "approved" }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("failed, kept, undone");
    }

    [Fact]
    public async Task Recording_an_ending_does_not_bring_a_conversation_to_the_top_of_the_list()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        await stream.ReadToEndAsync();
        using var client = fx.Client();
        var before = await client.GetStringAsync("/people/user-1/conversations");

        await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", Change().Handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = ConfirmationStatuses.Kept }, AgentContractsJsonContext.Default.ConfirmationOutcomePost));

        (await client.GetStringAsync("/people/user-1/conversations")).Should().Be(before);
    }
}
