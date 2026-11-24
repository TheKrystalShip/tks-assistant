using System.Net;
using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A tool that asks, end to end (decisions 0110 and 0114): the call waits on the person inside the turn, the person
/// answers on the plugin's route, and the call goes on as the person who answered, or the model is told it may not.
/// </summary>
public class AskTests
{
    private static Task<HttpResponseMessage> AnswerAsync(
        HttpClient browser, string turnId, string requestId, string reply, string? message = null) =>
        browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/assistant/turns/{turnId}/permissions/{requestId}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { reply, message }), Encoding.UTF8, "application/json"),
        });

    // The model calls clear_notes and the turn runs until the call asks the person.
    private static async Task<(BrowserSse Stream, string TurnId, BrowserFrame Asked)> AskedAsync(
        PluginFixture fx, HttpClient browser, string reply = "Your notebook is clear.", string conversation = "c1", string? messageId = null)
    {
        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say(reply));
        var stream = await fx.TurnAsync(browser, "clear my notes", conversation, messageId);
        var (started, _) = await stream.UntilAsync("turn.admitted");
        var (asked, _) = await stream.UntilAsync("permission.asked");
        return (stream, started.Str("turnId")!, asked);
    }

    [Fact]
    public async Task A_tool_that_asks_waits_on_the_person_and_runs_in_the_turn_once_they_allow_it()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var browser = fx.Browser();

        var (stream, turnId, asked) = await AskedAsync(fx, browser);
        await using var open = stream;

        asked.Str("request.tool").Should().Be("clear_notes");
        asked.Str("request.title").Should().Be("Clear the notebook");
        asked.Str("request.summary").Should().Be("Delete every note in the notebook.");
        asked.Str("request.permission").Should().Be("clear_notes");
        fx.Notes.Of("u1").Should().HaveCount(2, "nothing runs while the person decides");

        (await AnswerAsync(browser, turnId, asked.Str("request.requestId")!, "once")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Event).Should().ContainInOrder("permission.replied", "tool.progress", "tool.success", "turn.final");
        rest.First(f => f.Event == "permission.replied").Str("reply").Should().Be("once");
        rest.Single(f => f.Event == "tool.success").Str("text").Should().Be("Cleared 2 notes.");
        rest.Last().Str("text").Should().Be("Your notebook is clear.");
        fx.Notes.Of("u1").Should().BeEmpty();

        var history = JsonDocument.Parse(await browser.GetStringAsync("/assistant/conversations/c1")).RootElement;
        var permission = history.GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("permission");
        permission.GetProperty("reply").GetString().Should().Be("once");
        permission.GetProperty("request").GetProperty("title").GetString().Should().Be("Clear the notebook");
    }

    [Fact]
    public async Task A_rejection_leaves_everything_as_it_was_and_the_model_reads_OpenCodes_words()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        var (stream, turnId, asked) = await AskedAsync(fx, browser, reply: "I left your notes alone.");
        await using var open = stream;

        await AnswerAsync(browser, turnId, asked.Str("request.requestId")!, "reject", "keep them for now");

        var rest = await stream.ReadToEndAsync();
        rest.Single(f => f.Event == "tool.failed").Str("text").Should().EndWith(
            "The user rejected permission to use this specific tool call with the following feedback: keep them for now");
        rest.Last().Str("text").Should().Be("I left your notes alone.");
        fx.Notes.Of("u1").Should().ContainSingle();
    }

    [Fact]
    public async Task The_call_goes_on_as_the_person_who_answered_and_their_access_then_is_what_counts()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var writer = fx.Browser();
        using var reader = fx.Browser(role: "reader");
        var (stream, turnId, asked) = await AskedAsync(fx, writer, reply: "I could not clear it.");
        await using var open = stream;

        (await AnswerAsync(reader, turnId, asked.Str("request.requestId")!, "once")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Single(f => f.Event == "tool.failed").Str("text").Should().Contain("may read notes but not write them");
        fx.Notes.Of("u1").Should().ContainSingle("the person who answered may no longer write");
    }

    [Fact]
    public async Task Only_the_person_whose_turn_asked_may_answer()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var una = fx.Browser();
        using var bea = fx.Browser("u2", "Bea");
        var (stream, turnId, asked) = await AskedAsync(fx, una);
        await using var open = stream;

        var refused = await AnswerAsync(bea, turnId, asked.Str("request.requestId")!, "once");

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AnswerAsync(una, turnId, asked.Str("request.requestId")!, "maybe")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswerAsync(una, turnId, asked.Str("request.requestId")!, "reject")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AnswerAsync(una, turnId, asked.Str("request.requestId")!, "once")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it is answered");
    }

    [Fact]
    public async Task Always_lets_the_next_call_through_and_the_person_lists_and_removes_the_approval()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (first, turnId, asked) = await AskedAsync(fx, browser);
        await using (first)
        {
            await AnswerAsync(browser, turnId, asked.Str("request.requestId")!, "always");
            await first.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say("Cleared again."));
        await using (var second = await fx.TurnAsync(browser, "and again", messageId: "m2"))
            (await second.ReadToEndAsync()).Should().NotContain(f => f.Event == "permission.asked");

        var list = JsonDocument.Parse(await browser.GetStringAsync("/assistant/permissions")).RootElement;
        var approval = list.GetProperty("approvals").EnumerateArray().Should().ContainSingle().Subject;
        approval.GetProperty("permission").GetString().Should().Be("clear_notes");
        approval.GetProperty("title").GetString().Should().Be("Clear the notebook");
        list.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("permission").GetString())
            .Should().Contain(["clear_notes", "edit_note"], "the tools declare their defaults");

        (await browser.DeleteAsync($"/assistant/permissions/{approval.GetProperty("id").GetString()}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/permissions")).RootElement
            .GetProperty("approvals").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_tool_whose_default_allows_asks_nobody()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":1,"text":"uno"}""")), Steps.Say("Rewritten."));

        await using var stream = await fx.TurnAsync(browser, "rename it");
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Event == "permission.asked");
        fx.Notes.Of("u1").Should().Equal("uno");
    }

    [Fact]
    public async Task The_persons_event_stream_carries_the_ask_and_its_answer_with_the_persons_words()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        await using var events = await BrowserSse.OpenAsync(fx.Browser(), new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));
        var (stream, turnId, asked) = await AskedAsync(fx, browser);
        await using var open = stream;

        var told = (await events.UntilAsync("permission.asked")).Found;
        told.Str("request.requestId").Should().Be(asked.Str("request.requestId"));
        told.Str("conversationId").Should().Be("c1");
        told.Str("turnId").Should().Be(turnId);

        await AnswerAsync(browser, turnId, asked.Str("request.requestId")!, "reject", " keep them ");
        var replied = (await events.UntilAsync("permission.replied")).Found;
        replied.Str("reply").Should().Be("reject");
        replied.Str("message").Should().Be("keep them");
    }
}
