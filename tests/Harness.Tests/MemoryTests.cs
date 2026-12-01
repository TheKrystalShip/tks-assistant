using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A person's memory: shared by every plugin, relayed over its routes, written by the model's tools and read into a turn.</summary>
public class MemoryTests
{
    private const string Una = "user-1";

    private static async Task<HttpResponseMessage> PutAsync(
        HarnessFixture fx, string key, MemoryWrite write, string subject = Una, string? plugin = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(plugin);
        return await client.PutAsJsonAsync(HarnessRoutes.Memory(subject, key), write, AgentContractsJsonContext.Default.MemoryWrite);
    }

    private static async Task<MemoryList> ListAsync(HarnessFixture fx, string subject = Una, string? plugin = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(plugin);
        return (await client.GetFromJsonAsync(HarnessRoutes.Memories(subject), AgentContractsJsonContext.Default.MemoryList))!;
    }

    [Fact]
    public async Task An_agent_lists_the_memories_it_wrote_with_their_source_and_no_other_agents()
    {
        await using var fx = new HarnessFixture();

        (await PutAsync(fx, "Favourite Game", new MemoryWrite { Summary = "Prefers Terraria.", Body = "For tests." }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Fridays." }, plugin: HarnessFixture.MoviesKey);

        var own = await ListAsync(fx);
        var other = await ListAsync(fx, plugin: HarnessFixture.MoviesKey);

        own.Memories.Select(m => (m.Key, m.Plugin)).Should().Equal([("favourite-game", "kgsm")]);
        own.Memories.Single().Should().Match<MemoryEntry>(m => m.Body == "For tests." && m.Source == "person");
        other.Memories.Select(m => (m.Key, m.Plugin)).Should().Equal([("film-night", "movies")]);
    }

    [Fact]
    public async Task Each_agent_holds_its_own_lines_under_a_key_and_the_other_never_learns_of_them()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "tz", new MemoryWrite { Summary = "Lives in Girona." });

        var elsewhere = await PutAsync(fx, "tz", new MemoryWrite { Summary = "Moved to Lisbon." }, plugin: HarnessFixture.MoviesKey);
        using (var movies = fx.Client(HarnessFixture.MoviesKey))
            (await movies.DeleteAsync(HarnessRoutes.Memory(Una, "tz"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        elsewhere.StatusCode.Should().Be(HttpStatusCode.OK, "the key is the other agent's own, and nothing says another agent holds it");
        (await ListAsync(fx)).Memories.Should().ContainSingle().Which.Summary.Should().Be("Lives in Girona.");
        (await ListAsync(fx, plugin: HarnessFixture.MoviesKey)).Memories.Should().BeEmpty("the other agent forgot its own line");
    }

    [Fact]
    public async Task The_cap_is_each_agents_own()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Memory:MaxPerOwner"] = "1" });
        await PutAsync(fx, "one", new MemoryWrite { Summary = "ok" });

        (await PutAsync(fx, "two", new MemoryWrite { Summary = "ok" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutAsync(fx, "two", new MemoryWrite { Summary = "ok" }, plugin: HarnessFixture.MoviesKey)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_persons_memories_are_not_anothers()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "secret", new MemoryWrite { Summary = "Una's." }, subject: "user-1");

        (await ListAsync(fx, "user-2")).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task Writing_a_key_again_replaces_it_and_forgetting_is_idempotent()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "tz", new MemoryWrite { Summary = "Lives in Girona." });
        await PutAsync(fx, "tz", new MemoryWrite { Summary = "Moved to Lisbon." });

        var list = await ListAsync(fx);
        var memory = list.Memories.Should().ContainSingle().Subject;
        memory.Summary.Should().Be("Moved to Lisbon.");
        memory.Plugin.Should().Be("kgsm");

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "tz"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "tz"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(fx)).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task Writes_are_refused_past_the_bounds_in_the_words_the_tool_uses()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Memory:MaxPerOwner"] = "1",
            ["Memory:MaxSummaryLength"] = "10",
            ["Memory:MaxBodyLength"] = "20",
        });
        await PutAsync(fx, "one", new MemoryWrite { Summary = "ok" });

        var long_ = await PutAsync(fx, "two", new MemoryWrite { Summary = new string('x', 11) });
        var body = await PutAsync(fx, "two", new MemoryWrite { Summary = "ok", Body = new string('x', 21) });
        var noSummary = await PutAsync(fx, "two", new MemoryWrite());
        var full = await PutAsync(fx, "two", new MemoryWrite { Summary = "ok" });
        var rewrite = await PutAsync(fx, "one", new MemoryWrite { Summary = "still fine" });

        long_.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await long_.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message
            .Should().Contain("11 characters and the limit is 10");
        body.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noSummary.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await full.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.MemoryFull);
        rewrite.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_limits_are_read_from_the_harness()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Memory:MaxPerOwner"] = "7" });
        using var client = fx.Client();

        var limits = await client.GetFromJsonAsync(HarnessRoutes.MemoryLimits, AgentContractsJsonContext.Default.MemoryLimits);

        limits!.MaxPerPerson.Should().Be(7);
        limits.MaxSummaryLength.Should().BeGreaterThan(0);
    }

    // ---- in a turn ----------------------------------------------------------------------------

    [Fact]
    public async Task The_memory_block_carries_the_agents_own_saved_lines_newest_first_and_dated()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "older", new MemoryWrite { Summary = "Likes Factorio." });
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await PutAsync(fx, "newer", new MemoryWrite { Summary = "Plays Fridays." });
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Watches comedies." }, plugin: HarnessFixture.MoviesKey);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var messages = fx.Scheduler.Requests.Single().Messages;
        messages[^1].Content.Should().NotContain("Factorio");
        var block = messages[1].Content;
        block.Should().StartWith("<memory>\nSaved from earlier conversations with remember, newest first. Use the lines that bear on the request; some may be outdated. forget removes a line that is wrong:\n")
            .And.EndWith("</memory>").And.NotContain("<person>").And.NotContain("comedies");
        block.IndexOf("Plays Fridays.", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(block.IndexOf("Likes Factorio.", StringComparison.Ordinal));
        block.Should().MatchRegex(@"- Plays Fridays\. \(saved [A-Z][a-z]+day 2026-\d\d-\d\d\)");
    }

    [Fact]
    public async Task A_person_with_no_memories_adds_no_block()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Single().Messages.Count(m => m.Role == LlmRole.System).Should().Be(1);
    }

    [Fact]
    public async Task The_memory_stays_within_its_share_of_the_window_and_counts_what_it_leaves_out()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryIndexShare"] = "0.00002" });
        for (var i = 0; i < 20; i++)
            await PutAsync(fx, $"memory-{i:00}", new MemoryWrite { Summary = $"Fact number {i:00} about the person." });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        var listed = block.Split('\n').Count(l => l.StartsWith("- Fact number", StringComparison.Ordinal));
        listed.Should().BeInRange(1, 19);
        block.Should().Contain($"{20 - listed} older lines are not shown.");
    }

    [Fact]
    public async Task The_remember_tool_saves_a_line_for_the_turns_person_tagged_with_the_plugin_and_runs_in_process()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"text":"Prefers Terraria for tests."}""")),
            Steps.Say("Noted."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Single(f => f.Type == "tool.success").Str("text").Should().Be("Saved: Prefers Terraria for tests.");
        var memory = (await ListAsync(fx)).Memories.Should().ContainSingle().Subject;
        memory.Summary.Should().Be("Prefers Terraria for tests.");
        memory.Plugin.Should().Be("kgsm");
        memory.Source.Should().Be("conversation");
        (await ListAsync(fx, "user-2")).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task The_forget_tool_drops_the_line_holding_the_words_and_lists_the_lines_for_words_none_holds()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "keep", new MemoryWrite { Summary = "Stays." });
        await PutAsync(fx, "drop", new MemoryWrite { Summary = "Goes away." });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("forget", """{"text":"goes"}""")),
            Steps.Call(("forget", """{"text":"missing"}""")),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().Be("Forgotten: Goes away.");
        results[1].Should().StartWith("No saved line holds \"missing\".").And.Contain("- Stays.");
        (await ListAsync(fx)).Memories.Select(m => m.Key).Should().Equal("keep");
    }

    [Fact]
    public async Task The_memory_tools_act_on_the_turns_person_whatever_the_model_asks_for()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "theirs", new MemoryWrite { Summary = "Bo's secret." }, subject: "user-2");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("forget", """{"text":"secret","subject":"user-2","owner":"user-2"}""")),
            Steps.Say("Nothing."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type is "tool.success" or "tool.failed").Str("text").Should().NotContain("Bo's secret.");
        (await ListAsync(fx, "user-2")).Memories.Should().ContainSingle();
    }
}
