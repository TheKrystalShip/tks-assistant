using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A reversible tool changes at once and holds its undo: the person is shown the change with its edits,
/// keeps it or undoes it, and nothing about it waits for a confirmation.
/// </summary>
public class ChangeTests
{
    private static async Task<(string Handle, List<BrowserFrame> Frames)> ChangeAsync(PluginFixture fx, HttpClient browser)
    {
        fx.Notes.Add("u1", "buy milk");
        fx.Notes.Add("u1", "call mum");
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":2,"text":"call dad"}""")), Steps.Say("I rewrote note 2 to call dad."));
        await using var stream = await fx.TurnAsync(browser, "change note 2 to call dad");
        var frames = await stream.ReadToEndAsync();
        return (frames.Single(f => f.Event == "proposal").Str("handle")!, frames);
    }

    private static Task<HttpResponseMessage> DecideAsync(HttpClient browser, string handle, string decision) =>
        browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/assistant/confirm")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { handle, decision }), Encoding.UTF8, "application/json"),
        });

    private static async Task<JsonElement> ChangeOfAsync(HttpClient browser) =>
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/conversations/c1")).RootElement
            .GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation").Clone();

    [Fact]
    public async Task A_reversible_tool_changes_at_once_and_the_person_is_shown_the_change_with_its_edits()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var (_, frames) = await ChangeAsync(fx, browser);

        fx.Notes.Of("u1").Should().Equal("buy milk", "call dad");
        var change = frames.Single(f => f.Event == "proposal");
        change.Str("kind").Should().Be(ConfirmationKinds.Change);
        var edit = change.Data.GetProperty("edits")[0];
        edit.GetProperty("path").GetString().Should().Be("notebook");
        edit.GetProperty("before").GetString().Should().Be("buy milk\ncall mum");
        edit.GetProperty("after").GetString().Should().Be("buy milk\ncall dad");

        var reply = frames.Single(f => f.Event == "done").Str("text");
        reply.Should().NotContain("Awaiting your confirmation", "a change waits on nobody");
        var toolMessage = fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool);
        toolMessage.Content.Should().Contain("It is done; the person can undo it.");

        var recorded = await ChangeOfAsync(browser);
        recorded.GetProperty("kind").GetString().Should().Be(ConfirmationKinds.Change);
        recorded.GetProperty("edits")[0].GetProperty("after").GetString().Should().Be("buy milk\ncall dad");
    }

    [Fact]
    public async Task Undo_puts_back_what_was_there_and_the_conversation_records_it_undone()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ChangeAsync(fx, browser);

        var response = await DecideAsync(browser, handle, "undo");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        result.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Undone);
        result.GetProperty("decision").GetString().Should().Be("undo");
        fx.Notes.Of("u1").Should().Equal("buy milk", "call mum");
        (await ChangeOfAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Undone);
    }

    [Fact]
    public async Task An_undo_whose_target_changed_since_fails_and_leaves_it_as_it_is()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ChangeAsync(fx, browser);
        fx.Notes.Replace("u1", 1, "call dad", "call grandma");

        var result = JsonDocument.Parse(await (await DecideAsync(browser, handle, "undo")).Content.ReadAsStringAsync()).RootElement;

        result.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Failed);
        result.GetProperty("text").GetString().Should().Contain("changed again since");
        fx.Notes.Of("u1").Should().Equal("buy milk", "call grandma");
    }

    [Fact]
    public async Task Keep_leaves_the_change_and_records_it_kept()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ChangeAsync(fx, browser);

        var result = JsonDocument.Parse(await (await DecideAsync(browser, handle, "keep")).Content.ReadAsStringAsync()).RootElement;

        result.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Kept);
        fx.Notes.Of("u1").Should().Equal("buy milk", "call dad");
        (await ChangeOfAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Kept);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("decline")]
    public async Task A_proposals_decision_on_a_change_is_refused_and_spends_nothing(string decision)
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ChangeAsync(fx, browser);

        (await DecideAsync(browser, handle, decision)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await DecideAsync(browser, handle, "undo")).StatusCode.Should().Be(HttpStatusCode.OK, "the change was still there to undo");
    }

    [Fact]
    public async Task On_the_next_turn_the_model_is_told_the_person_undid_the_change()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ChangeAsync(fx, browser);
        (await DecideAsync(browser, handle, "undo")).EnsureSuccessStatusCode();

        fx.Scheduler.Enqueue(Steps.Say("Note 2 is back to call mum."));
        await using (var next = await fx.TurnAsync(browser, "what does note 2 say?"))
            await next.ReadToEndAsync();

        var prompt = fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.User).Content;
        prompt.Should().Contain("<since_your_last_reply>").And.Contain("The person undid your change: Rewrote note 2");
    }
}
