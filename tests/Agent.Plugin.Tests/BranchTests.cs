using System.Net;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A conversation branched from another reads the original's turns through the cut. What an inherited
/// edit still waits on is read and decided against the conversation that made it.
/// </summary>
public class BranchTests
{
    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpClient browser, string id) =>
        JsonDocument.Parse(await browser.GetStringAsync($"/assistant/conversations/{id}")).RootElement.Clone();

    // Turn one of "c1" prepares an edit of note 2; the recordId of that turn is where the branch is cut.
    private static async Task<(string Handle, long RecordId)> EditInC1Async(PluginFixture fx, HttpClient browser)
    {
        fx.Notes.Add("u1", "buy milk");
        fx.Notes.Add("u1", "call mum");
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":2,"text":"call dad"}""")), Steps.Say("Note 2 will read call dad once you keep it."));
        await using var stream = await fx.TurnAsync(browser, "change note 2 to call dad");
        var frames = await stream.ReadToEndAsync();
        var recordId = (await ReadAsync(browser, "c1")).GetProperty("entries")[0].GetProperty("recordId").GetInt64();
        return (frames.Single(f => f.Event == "proposal").Str("handle")!, recordId);
    }

    private static async Task<HttpResponseMessage> BranchAsync(HttpClient browser, string from, string id, long? through) =>
        await browser.PostAsync($"/assistant/conversations/{from}/branches", Json(new Dictionary<string, object?>
        {
            ["conversationId"] = id,
            ["throughRecordId"] = through,
        }));

    private static async Task<string> NotesSeenAsync(PluginFixture fx, HttpClient browser, string conversation)
    {
        fx.Scheduler.Enqueue(Steps.Call(("list_notes", "{}")), Steps.Say("Here they are."));
        await using (var next = await fx.TurnAsync(browser, "what are my notes?", conversation))
            await next.ReadToEndAsync();
        return fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool).Content;
    }

    [Fact]
    public async Task A_branch_shows_the_edit_the_original_had_not_decided_and_not_one_made_after_the_cut()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (_, recordId) = await EditInC1Async(fx, browser);

        // A second edit of the original, after the cut.
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":1,"text":"buy bread"}""")), Steps.Say("Note 1 will read buy bread."));
        await using (var later = await fx.TurnAsync(browser, "change note 1 to buy bread"))
            await later.ReadToEndAsync();

        using var made = await BranchAsync(browser, "c1", "b1", recordId);
        made.StatusCode.Should().Be(HttpStatusCode.Created);

        (await NotesSeenAsync(fx, browser, "b1")).Should().Be("1. buy milk\n2. call dad");
        (await NotesSeenAsync(fx, browser, "c1")).Should().Be("1. buy bread\n2. call dad");
    }

    [Fact]
    public async Task An_inherited_edit_is_kept_against_the_conversation_that_made_it_and_reads_kept_from_both()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, recordId) = await EditInC1Async(fx, browser);
        using var made = await BranchAsync(browser, "c1", "b1", recordId);
        made.EnsureSuccessStatusCode();

        var changes = await fx.Harness.HeldChangesAsync("u1", "b1");
        var held = changes.Changes.Should().ContainSingle().Subject;
        held.ConversationId.Should().Be("c1", "the dock decides an inherited edit against the conversation that holds it");

        using var decided = await browser.PostAsync("/assistant/confirm", Json(new { handle, decision = "keep", conversationId = held.ConversationId }));
        decided.EnsureSuccessStatusCode();

        fx.Notes.Of("u1").Should().Equal("buy milk", "call dad");
        foreach (var id in new[] { "c1", "b1" })
            (await ReadAsync(browser, id)).GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0]
                .GetProperty("confirmation").GetProperty("resolution").GetProperty("status").GetString()
                .Should().Be(ConfirmationStatuses.Kept, $"{id} reads the one decision");
    }

    [Fact]
    public async Task The_persons_events_announce_a_branch_with_the_conversation_it_came_from()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (_, recordId) = await EditInC1Async(fx, browser);
        await using var surface = await BrowserSse.OpenAsync(
            fx.Browser(), new HttpRequestMessage(HttpMethod.Get, "/assistant/events"));

        using var made = await BranchAsync(browser, "c1", "b1", recordId);
        made.EnsureSuccessStatusCode();

        var started = (await surface.UntilAsync("conversation.started")).Found;
        started.Str("conversationId").Should().Be("b1");
        var from = started.Data.GetProperty("branchedFrom");
        from.GetProperty("conversationId").GetString().Should().Be("c1");
        from.GetProperty("title").GetString().Should().Be("change note 2 to call dad");
        from.GetProperty("throughRecordId").GetInt64().Should().Be(recordId);
    }
}
