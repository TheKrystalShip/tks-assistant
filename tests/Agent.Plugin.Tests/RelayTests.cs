using System.Net;
using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class RelayTests
{
    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<long> RecordAsync(PluginFixture fx, HttpClient browser, string conversation = "c1")
    {
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"milk"}""")), Steps.Say("Saved."));
        await using var stream = await fx.TurnAsync(browser, "note milk", conversation);
        return (await stream.ReadToEndAsync()).Last().Data.GetProperty("recordId").GetInt64();
    }

    [Fact]
    public async Task A_person_lists_reads_and_hides_only_their_own_conversations()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        await RecordAsync(fx, browser);

        var list = await ReadAsync(await browser.GetAsync("/assistant/conversations"));
        var conversation = list.GetProperty("conversations").EnumerateArray().Should().ContainSingle().Subject;
        conversation.GetProperty("id").GetString().Should().Be("c1");
        conversation.GetProperty("turnCount").GetInt32().Should().Be(1);
        conversation.GetProperty("title").GetString().Should().Be("note milk");

        var history = await ReadAsync(await browser.GetAsync("/assistant/conversations/c1"));
        var turn = history.GetProperty("entries")[0].GetProperty("turn");
        turn.GetProperty("prompt").GetString().Should().Be("note milk");
        turn.GetProperty("tools")[0].GetProperty("tool").GetString().Should().Be("add_note");
        turn.GetProperty("tools")[0].GetProperty("card").GetProperty("count").GetInt32().Should().Be(1);

        using var other = fx.Browser("u2", "Ben");
        (await ReadAsync(await other.GetAsync("/assistant/conversations"))).GetProperty("conversations").GetArrayLength().Should().Be(0);
        (await ReadAsync(await other.GetAsync("/assistant/conversations/c1"))).GetProperty("entries").GetArrayLength().Should().Be(0);

        (await browser.DeleteAsync("/assistant/conversations/c1")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadAsync(await browser.GetAsync("/assistant/conversations"))).GetProperty("conversations").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_person_starts_a_conversation_and_rates_a_turn()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var started = await browser.PostAsync("/assistant/conversations", Json("""{"conversationId":"fresh"}"""));
        started.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadAsync(started)).GetProperty("id").GetString().Should().Be("fresh");
        var minted = await browser.PostAsync("/assistant/conversations", Json(""));
        (await ReadAsync(minted)).GetProperty("id").GetString().Should().NotBeNullOrEmpty();

        var record = await RecordAsync(fx, browser);
        var rated = await browser.PostAsync($"/assistant/conversations/c1/turns/{record}/feedback", Json("""{"rating":"up"}"""));
        rated.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var unknown = await browser.PostAsync("/assistant/conversations/c1/turns/9999/feedback", Json("""{"rating":"up"}"""));
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadAsync(unknown)).GetProperty("code").GetString().Should().Be("not-found");
    }

    [Fact]
    public async Task Compacting_a_conversation_names_the_plugins_profile_for_the_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        await RecordAsync(fx, browser);
        fx.Scheduler.CompletionText = "## Objective\nTalk.";

        var compacted = await browser.PostAsync("/assistant/conversations/c1/compact", Json("{}"));

        compacted.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync(compacted);
        result.GetProperty("compacted").GetBoolean().Should().BeTrue();
        result.GetProperty("summary").GetString().Should().StartWith(fx.Scheduler.CompletionText);
        fx.Scheduler.Completions.Should().ContainSingle().Which.Family.Should().Be($"notes:{fx.Registration.Hash}");
    }

    [Fact]
    public async Task Memory_is_the_persons_own_and_is_tagged_with_the_plugin()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var written = await browser.PutAsync("/assistant/memories/Fav Colour", Json("""{"summary":"Likes blue."}"""));
        written.StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = await ReadAsync(written);
        entry.GetProperty("key").GetString().Should().Be("fav-colour");
        entry.GetProperty("plugin").GetString().Should().Be("notes");
        entry.GetProperty("source").GetString().Should().Be("person");

        var list = await ReadAsync(await browser.GetAsync("/assistant/memories"));
        list.GetProperty("memories").EnumerateArray().Should().ContainSingle().Which.GetProperty("summary").GetString().Should().Be("Likes blue.");
        using var other = fx.Browser("u2", "Ben");
        (await ReadAsync(await other.GetAsync("/assistant/memories"))).GetProperty("memories").GetArrayLength().Should().Be(0);

        (await ReadAsync(await browser.GetAsync("/assistant/memories/limits"))).GetProperty("maxPerPerson").GetInt32().Should().BeGreaterThan(0);

        (await browser.DeleteAsync("/assistant/memories/fav-colour")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadAsync(await browser.GetAsync("/assistant/memories"))).GetProperty("memories").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_memory_write_the_harness_refuses_is_a_refusal_with_a_sentence_and_a_code()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var refused = await browser.PutAsync("/assistant/memories/k", Json("{}"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ReadAsync(refused);
        body.GetProperty("code").GetString().Should().Be("bad-request");
        body.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Commands_are_the_harnesses_run_for_the_signed_in_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var listed = await ReadAsync(await browser.GetAsync("/assistant/commands"));
        listed.GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("name").GetString())
            .Should().Contain(["help", "new", "think", "compact", "memory"]);

        var think = await ReadAsync(await browser.PostAsync(
            "/assistant/commands/think", Json("""{"conversationId":"c1","argument":"on"}""")));
        think.GetProperty("state").GetBoolean().Should().BeTrue();

        var created = await ReadAsync(await browser.PostAsync("/assistant/commands/new", Json("""{"conversationId":"fresh"}""")));
        created.GetProperty("conversationId").GetString().Should().Be("fresh");

        var compact = await ReadAsync(await browser.PostAsync(
            "/assistant/commands/compact", Json("""{"conversationId":"c1"}""")));
        compact.GetProperty("command").GetString().Should().Be("compact");

        var unknown = await browser.PostAsync("/assistant/commands/nope", Json("{}"));
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_relayed_route_answers_401_to_somebody_who_is_not_signed_in()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var nobody = fx.Browser(subject: null);

        foreach (var route in new[] { "conversations", "conversations/c1", "memories", "memories/limits", "commands", "tools", "skills", "turns/t1/events" })
            (await nobody.GetAsync($"/assistant/{route}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, route);
        (await nobody.DeleteAsync("/assistant/turns/t1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PutAsync("/assistant/memories/k", Json("""{"summary":"x"}"""))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
