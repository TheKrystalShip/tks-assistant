using System.Net;
using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class EventsTests
{
    private static Task<BrowserSse> FollowAsync(PluginFixture fx, string subject = "u1", string query = "") =>
        BrowserSse.OpenAsync(fx.Browser(subject, subject), new HttpRequestMessage(HttpMethod.Get, "/assistant/events" + query));

    private static async Task StartConversationAsync(PluginFixture fx, string id, string subject = "u1")
    {
        using var browser = fx.Browser(subject, subject);
        using var response = await browser.PostAsync(
            "/assistant/conversations", new StringContent($$"""{"conversationId":"{{id}}"}""", Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_change_made_through_one_surface_reaches_every_surface_of_the_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await using var phone = await FollowAsync(fx);
        await using var laptop = await FollowAsync(fx);

        await StartConversationAsync(fx, "trip");

        foreach (var surface in new[] { phone, laptop })
        {
            var started = (await surface.UntilAsync("conversation.started")).Found;
            started.Str("conversationId").Should().Be("trip");
            started.Id.Should().Be(1);
            started.Data.GetProperty("type").GetString().Should().Be("conversation.started");
        }
    }

    [Fact]
    public async Task A_person_sees_only_their_own_events()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await using var dos = await FollowAsync(fx, "u2");

        await StartConversationAsync(fx, "uno-only", "u1");
        await StartConversationAsync(fx, "dos-only", "u2");

        (await dos.NextAsync())!.Str("conversationId").Should().Be("dos-only");
    }

    [Fact]
    public async Task A_surface_that_reconnects_is_replayed_what_it_missed_by_its_last_id()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await StartConversationAsync(fx, "a");
        await StartConversationAsync(fx, "b");
        await StartConversationAsync(fx, "c");

        await using var back = await FollowAsync(fx, query: "?after=1");

        var b = (await back.NextAsync())!;
        b.Str("conversationId").Should().Be("b");
        b.Id.Should().Be(2);
        (await back.NextAsync())!.Str("conversationId").Should().Be("c");
    }

    [Fact]
    public async Task A_position_from_a_log_the_harness_no_longer_holds_is_told_so()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await StartConversationAsync(fx, "a");

        await using var stale = await FollowAsync(fx, query: "?after=99");

        var gap = (await stale.NextAsync())!;
        gap.Event.Should().Be("log.gap");
        gap.Data.GetProperty("firstSeq").GetInt64().Should().Be(1);
        gap.Id.Should().BeNull("a gap is not an event of the log");
    }

    [Fact]
    public async Task A_turn_recorded_is_an_event_on_surfaces_that_were_not_on_the_turn()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using (var turn = await fx.TurnAsync(fx.Browser(), "hi", "c9"))
            await turn.ReadToEndAsync();

        var updated = (await other.UntilAsync("conversation.updated")).Found;
        updated.Str("conversationId").Should().Be("c9");
        updated.Str("change").Should().Be("turn");
    }

    [Fact]
    public async Task A_change_reaches_the_surfaces_off_the_turn_and_so_does_how_it_ended()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        await using var other = await FollowAsync(fx);
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":1,"text":"uno"}""")), Steps.Say("Rewritten."));
        await using var turn = await fx.TurnAsync(browser, "rename it", "c1");
        var handle = (await turn.ReadToEndAsync()).Single(f => f.Event == "tool.confirmation").Str("confirmation.handle")!;

        var made = (await other.UntilAsync("confirmation.pending")).Found;
        made.Str("confirmation.handle").Should().Be(handle);
        made.Str("confirmation.verb").Should().Be("edit");
        made.Str("confirmation.kind").Should().Be("change");
        made.Data.GetProperty("confirmation").TryGetProperty("payload", out _).Should().BeFalse("the plugin's payload never reaches a person's surface");
        made.Str("conversationId").Should().Be("c1");

        using var response = await browser.PostAsync(
            "/assistant/confirm", new StringContent(JsonSerializer.Serialize(new { handle, decision = "undo" }), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var (resolved, before) = await other.UntilAsync("confirmation.resolved");
        before.Select(f => f.Event).Should().Contain("confirmation.running", "the plugin adds what only it knows: the undo has started");
        before.Single(f => f.Event == "confirmation.running").Str("handle").Should().Be(handle);
        resolved.Str("handle").Should().Be(handle);
        resolved.Str("resolution.status").Should().Be("undone");
        resolved.Str("resolution.result").Should().Be("Note 1 reads 'one' again.");
        resolved.Id.Should().NotBeNull();
    }

    [Fact]
    public async Task The_stream_needs_a_signed_in_person_and_a_harness_to_follow()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var nobody = fx.Browser(subject: null);

        (await nobody.GetAsync("/assistant/events")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        fx.Gate.Open = false;
        using var browser = fx.Browser();
        (await browser.GetAsync("/assistant/events")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
