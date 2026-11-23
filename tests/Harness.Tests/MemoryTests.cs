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
    public async Task A_memory_written_through_one_plugin_is_listed_through_another_with_its_source()
    {
        await using var fx = new HarnessFixture();

        (await PutAsync(fx, "Favourite Game", new MemoryWrite { Summary = "Prefers Terraria.", Body = "For tests." }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Fridays." }, plugin: HarnessFixture.MoviesKey);

        var list = await ListAsync(fx, plugin: HarnessFixture.MoviesKey);

        list.Memories.Select(m => (m.Key, m.Plugin)).Should().BeEquivalentTo(
            [("favourite-game", "kgsm"), ("film-night", "movies")]);
        list.Memories.First(m => m.Key == "favourite-game").Should().Match<MemoryEntry>(
            m => m.Body == "For tests." && m.Source == "person");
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
        await PutAsync(fx, "tz", new MemoryWrite { Summary = "Moved to Lisbon." }, plugin: HarnessFixture.MoviesKey);

        var list = await ListAsync(fx);
        var memory = list.Memories.Should().ContainSingle().Subject;
        memory.Summary.Should().Be("Moved to Lisbon.");
        memory.Plugin.Should().Be("movies");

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
    public async Task The_person_block_carries_the_notes_newest_first_naming_other_plugins()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "older", new MemoryWrite { Summary = "Likes Factorio." });
        await Task.Delay(20);
        await PutAsync(fx, "newer", new MemoryWrite { Summary = "Plays Fridays." }, plugin: HarnessFixture.MoviesKey);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var messages = fx.Scheduler.Requests.Single().Messages;
        messages[^1].Content.Should().NotContain("Factorio");
        var reminder = messages[1].Content;
        reminder.Should().StartWith("<person>").And.Contain("Notes, things they told you, newest first; recall reads one in full:\n");
        reminder.IndexOf("newer:", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(reminder.IndexOf("older:", StringComparison.Ordinal));
        reminder.Should().Contain("newer: Plays Fridays. (2026-").And.Contain("via movies");
        var older = reminder.Split('\n').Single(l => l.StartsWith("- older:", StringComparison.Ordinal));
        older.Should().Contain("Likes Factorio.").And.NotContain("via");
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
    public async Task The_index_stays_within_its_share_of_the_window_and_counts_what_it_leaves_out()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryIndexShare"] = "0.00002" });
        for (var i = 0; i < 20; i++)
            await PutAsync(fx, $"memory-{i:00}", new MemoryWrite { Summary = "A fact about the person." });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        var listed = block.Split('\n').Count(l => l.StartsWith("- memory-", StringComparison.Ordinal));
        listed.Should().BeInRange(1, 19);
        block.Should().Contain($"{20 - listed} older notes are not listed here.");
    }

    [Fact]
    public async Task The_remember_tool_writes_the_turns_persons_memory_tagged_with_the_plugin_and_runs_in_process()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"key":"Test Game","summary":"Prefers Terraria for tests."}""")),
            Steps.Say("Noted."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called");
        frames.Single(f => f.Type == "tool.success").Str("text").Should().Contain("Remembered, under the key 'test-game'");
        var memory = (await ListAsync(fx)).Memories.Should().ContainSingle().Subject;
        memory.Plugin.Should().Be("kgsm");
        memory.Source.Should().Be("conversation");
        (await ListAsync(fx, "user-2")).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task The_recall_tool_reads_a_memory_another_plugin_wrote_and_says_which()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Fridays.", Body = "Before 22:00." }, plugin: HarnessFixture.MoviesKey);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"key":"film-night"}""")), Steps.Say("Fridays."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var text = frames.Single(f => f.Type == "tool.success").Str("text")!;
        text.Should().Contain("film-night").And.Contain("via movies").And.Contain("Fridays.").And.Contain("Before 22:00.");
    }

    [Fact]
    public async Task The_forget_tool_drops_a_memory_and_an_unknown_key_lists_the_ones_that_exist()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "keep", new MemoryWrite { Summary = "Stays." });
        await PutAsync(fx, "drop", new MemoryWrite { Summary = "Goes." });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("forget", """{"key":"drop"}""")),
            Steps.Call(("forget", """{"key":"missing"}""")),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().Contain("Forgotten");
        results[1].Should().Contain("Nothing has the key 'missing'").And.Contain("'keep'");
        (await ListAsync(fx)).Memories.Select(m => m.Key).Should().Equal("keep");
    }

    [Fact]
    public async Task The_memory_tools_act_on_the_turns_person_whatever_the_model_asks_for()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "theirs", new MemoryWrite { Summary = "Bo's secret." }, subject: "user-2");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"key":"theirs","subject":"user-2","owner":"user-2"}""")),
            Steps.Say("Nothing."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type is "tool.success" or "tool.failed").Str("text")
            .Should().NotContain("Bo's secret.");
    }
}
