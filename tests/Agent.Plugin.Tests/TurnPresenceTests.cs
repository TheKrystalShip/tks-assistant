using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.TestHost;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>A person's running turn seen from another surface, through the plugin.</summary>
public class TurnPresenceTests
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<BrowserFrame> UntilAsync(BrowserSse events, string name, Func<BrowserFrame, bool>? where = null)
    {
        while (await events.NextAsync() is { } frame)
            if (frame.Event == name && (where is null || where(frame)))
                return frame;
        throw new InvalidOperationException($"No {name} frame arrived.");
    }

    [Fact]
    public async Task Another_tab_is_told_a_turn_started_and_ended_and_can_follow_it_by_its_turn_id()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var tab = fx.Browser();
        using var other = fx.Browser();
        await using var events = await BrowserSse.OpenAsync(
            other, new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        fx.Scheduler.Enqueue(Steps.Say("Hello there."));

        await using var turn = await fx.TurnAsync(tab, "hi", "c5");
        var own = await turn.ReadToEndAsync();

        var started = await UntilAsync(events, "turn.started");
        started.Str("conversationId").Should().Be("c5");
        started.Str("prompt").Should().Be("hi");
        started.Str("startedBy").Should().Be("Una");
        started.Str("turnId").Should().Be(own.First().Str("turnId"));
        var ended = await UntilAsync(events, "turn.ended");
        ended.Str("outcome").Should().Be("ok");
        ended.Str("turnId").Should().Be(started.Str("turnId"));

        await using var follow = await BrowserSse.OpenAsync(
            other, new HttpRequestMessage(HttpMethod.Get, $"/assistant/turns/{started.Str("turnId")}/events"));
        var replay = await follow.ReadToEndAsync();
        replay.Select(f => f.Event).Should().ContainInOrder("turn.admitted", "text.delta", "turn.final");
    }

    [Fact]
    public async Task A_message_on_a_busy_conversation_is_held_and_a_queued_one_runs_as_its_own_turn_once_the_turn_ends()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var tab = fx.Browser();
        using var other = fx.Browser();
        await using var events = await BrowserSse.OpenAsync(other, new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "First."), Steps.Say("Second."));

        await using var first = await fx.TurnAsync(tab, "long", "c1", "m1");
        var firstId = (await first.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);

        await using (var queued = await fx.TurnAsync(tab, "next", "c1", "m2", more: new Dictionary<string, object?> { ["delivery"] = "queue" }))
        {
            var held = (await queued.ReadToEndAsync()).Should().ContainSingle().Subject;
            held.Event.Should().Be("input.held");
            (held.Str("delivery"), held.Str("turnId")).Should().Be(("queue", firstId));
        }

        var inbox = await UntilAsync(events, "inbox.updated");
        inbox.Data.GetProperty("inputs").GetArrayLength().Should().Be(1);

        gate.SetResult();
        (await first.ReadToEndAsync()).Last().Str("text").Should().Be("First.");

        // The plugin starts the queued message's turn itself once the first ends, as the person.
        var started = await UntilAsync(events, "turn.started", f => f.Str("prompt") == "next");
        var ended = await UntilAsync(events, "turn.ended", f => f.Str("turnId") == started.Str("turnId"));
        ended.Str("outcome").Should().Be("ok");
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_surface_on_another_process_follows_and_cancels_only_the_persons_own_turn()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var tab = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var turn = await fx.TurnAsync(tab, "long", "c1");
        var turnId = (await turn.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);

        // A second process of the plugin has never seen this turn.
        var second = await fx.RestartedPluginAsync(null);
        using var sameAgain = PluginFixture.BrowserOf(second);
        using var someoneElse = PluginFixture.BrowserOf(second, "u2", "Bo");

        (await someoneElse.GetAsync($"/assistant/turns/{turnId}/events")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await someoneElse.DeleteAsync($"/assistant/turns/{turnId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadAsync(await someoneElse.GetAsync("/assistant/turns"))).GetProperty("turns").GetArrayLength().Should().Be(0);

        var listed = (await ReadAsync(await sameAgain.GetAsync("/assistant/turns"))).GetProperty("turns")[0];
        listed.GetProperty("turnId").GetString().Should().Be(turnId);
        listed.GetProperty("prompt").GetString().Should().Be("long");
        await using var follow = await BrowserSse.OpenAsync(
            sameAgain, new HttpRequestMessage(HttpMethod.Get, $"/assistant/turns/{turnId}/events"));
        (await follow.NextAsync())!.Str("conversationId").Should().Be("c1");

        (await sameAgain.DeleteAsync($"/assistant/turns/{turnId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await follow.ReadToEndAsync()).Last().Event.Should().Be("turn.error");
    }
}
