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
    private static async Task<(Turn Stream, string TurnId)> ChangeAsync(
        HarnessFixture fx, string hash, string reply, PendingConfirmation? proposal = null)
    {
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"Ketchup"}""")), Steps.Say(reply));
        var stream = await fx.OpenTurnAsync(hash, prompt: "start it");
        var called = await stream.CalledAsync();
        var turnId = stream.Id;
        var answer = await fx.PostResultAsync(turnId, called.CallId, new ToolResultPost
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
        var rest = await stream.EndedAsync();

        rest.StopReason.Should().Be("end_turn");
        var call = rest.Done().Single();
        call.Tool.Should().Be("start_server");
        var proposal = call.Change!;
        proposal.Handle.Should().Be(Change().Handle);
        proposal.Verb.Should().Be("start");
        proposal.Kind.Should().Be("change");
        proposal.Subject.Should().Be("Ketchup");
        proposal.Summary.Should().Be("Started the Ketchup server.");
        proposal.Resolution.Should().BeNull("it is waiting");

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
        var called = await stream.CalledAsync();
        var turnId = stream.Id;

        var refused = await fx.PostResultAsync(turnId, called.CallId, new ToolResultPost { Text = "up", Pending = Change() });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("only a reversible tool makes a change, and get_status is not one");
    }

    [Fact]
    public async Task A_held_entry_that_is_not_a_change_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"Ketchup"}""")), Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var called = await stream.CalledAsync();

        var proposal = await fx.PostResultAsync(stream.Id, called.CallId,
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
        var called = await stream.CalledAsync();
        var turnId = stream.Id;
        var callId = called.CallId;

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
        await stream.EndedAsync();

        await fx.RecordChangeAsync("c1", Change().Handle, ConfirmationStatuses.Undone, "Stopped Ketchup.");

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
        var called = await stream.CalledAsync();
        await fx.PostResultAsync(stream.Id, called.CallId, new ToolResultPost { Text = "Proposed.", Pending = Change() });
        await stream.UntilAsync(t => t.Calls.Any(c => c.Change is not null));

        // The record of the turn does not exist yet, and the ending is read when it does.
        await fx.RecordChangeAsync("c1", Change().Handle, ConfirmationStatuses.Kept);
        await stream.StopAsync();
        await stream.EndedAsync();

        (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution").GetProperty("status").GetString().Should().Be("kept");
    }

    [Fact]
    public async Task The_latest_ending_stands()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        await stream.EndedAsync();

        foreach (var status in new[] { ConfirmationStatuses.Failed, ConfirmationStatuses.Undone })
            await fx.RecordChangeAsync("c1", Change().Handle, status);

        var resolution = (await HistoryAsync(fx)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
            .GetProperty("confirmation").GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("undone");
    }

    [Fact]
    public async Task A_decision_that_is_neither_of_the_two_is_refused()
    {
        await using var fx = new HarnessFixture();

        var approve = () => fx.DecideAsync("c1", "h", "approved");

        (await approve.Should().ThrowAsync<AcpRefusedException>()).Which.Should()
            .Match<AcpRefusedException>(e => e.Status == 400 && e.Message.Contains("keep, undo"));
    }

    [Fact]
    public async Task Recording_an_ending_does_not_bring_a_conversation_to_the_top_of_the_list()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        var (stream, _) = await ChangeAsync(fx, hash, "I started it.");
        await using var open = stream;
        await stream.EndedAsync();
        using var client = fx.Client();
        var before = await client.GetStringAsync("/people/user-1/conversations");

        await fx.RecordChangeAsync("c1", Change().Handle, ConfirmationStatuses.Kept);

        (await client.GetStringAsync("/people/user-1/conversations")).Should().Be(before);
    }
}
