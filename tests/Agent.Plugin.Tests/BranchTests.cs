using System.Net;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A conversation branched from another reads the original's turns through the cut. An inherited change the
/// person may still undo is read and decided against the conversation that made it.
/// </summary>
public class BranchTests
{
    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpClient browser, string id) =>
        JsonDocument.Parse(await browser.GetStringAsync($"/assistant/conversations/{id}")).RootElement.Clone();

    // Turn one of "c1" rewrites note 2; the recordId of that turn is where the branch is cut.
    private static async Task<(string Handle, long RecordId)> EditInC1Async(PluginFixture fx, HttpClient browser)
    {
        fx.Notes.Add("u1", "buy milk");
        fx.Notes.Add("u1", "call mum");
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":2,"text":"call dad"}""")), Steps.Say("Note 2 reads call dad."));
        await using var stream = await fx.TurnAsync(browser, "change note 2 to call dad");
        var frames = await stream.ReadToEndAsync();
        var recordId = (await ReadAsync(browser, "c1")).GetProperty("entries")[0].GetProperty("recordId").GetInt64();
        return (frames.Single(f => f.Event == "tool.confirmation").Str("confirmation.handle")!, recordId);
    }

    private static async Task<HttpResponseMessage> BranchAsync(HttpClient browser, string from, string id, long? through) =>
        await browser.PostAsync($"/assistant/conversations/{from}/branches", Json(new Dictionary<string, object?>
        {
            ["conversationId"] = id,
            ["throughRecordId"] = through,
        }));

    [Fact]
    public async Task An_inherited_change_is_kept_against_the_conversation_that_made_it_and_reads_kept_from_both()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, recordId) = await EditInC1Async(fx, browser);
        using var made = await BranchAsync(browser, "c1", "b1", recordId);
        made.EnsureSuccessStatusCode();

        var changes = await fx.Harness.HeldChangesAsync("u1", "b1");
        var held = changes.Changes.Should().ContainSingle().Subject;
        held.ConversationId.Should().Be("c1", "the dock decides an inherited change against the conversation that holds it");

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
