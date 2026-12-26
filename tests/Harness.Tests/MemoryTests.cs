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
        HarnessFixture fx, string key, MemoryWrite write, string subject = Una, string? plugin = "kgsm")
    {
        using var client = fx.Client(plugin);
        return await client.PutAsJsonAsync(HarnessRoutes.Memory(subject, key), write, AgentContractsJsonContext.Default.MemoryWrite);
    }

    private static async Task<MemoryList> ListAsync(HarnessFixture fx, string subject = Una, string? plugin = "kgsm")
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
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Fridays." }, plugin: "movies");

        var own = await ListAsync(fx);
        var other = await ListAsync(fx, plugin: "movies");

        own.Memories.Select(m => (m.Key, m.Plugin)).Should().Equal([("favourite-game", "kgsm")]);
        own.Memories.Single().Should().Match<MemoryEntry>(m => m.Body == "For tests." && m.Source == "person");
        other.Memories.Select(m => (m.Key, m.Plugin)).Should().Equal([("film-night", "movies")]);
    }

    [Fact]
    public async Task Each_agent_holds_its_own_lines_under_a_key_and_the_other_never_learns_of_them()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "tz", new MemoryWrite { Summary = "Lives in Girona." });

        var elsewhere = await PutAsync(fx, "tz", new MemoryWrite { Summary = "Moved to Lisbon." }, plugin: "movies");
        using (var movies = fx.Client("movies"))
            (await movies.DeleteAsync(HarnessRoutes.Memory(Una, "tz"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        elsewhere.StatusCode.Should().Be(HttpStatusCode.OK, "the key is the other agent's own, and nothing says another agent holds it");
        (await ListAsync(fx)).Memories.Should().ContainSingle().Which.Summary.Should().Be("Lives in Girona.");
        (await ListAsync(fx, plugin: "movies")).Memories.Should().BeEmpty("the other agent forgot its own line");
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
            ["Memory:MaxSummaryLength"] = "10",
        });

        var long_ = await PutAsync(fx, "two", new MemoryWrite { Summary = new string('x', 11) });
        var noSummary = await PutAsync(fx, "two", new MemoryWrite());
        var badDay = await PutAsync(fx, "two", new MemoryWrite { Summary = "ok", Until = "12/12/2026" });
        var longBody = await PutAsync(fx, "two", new MemoryWrite { Summary = "ok", Body = new string('x', 100_000) });

        long_.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await long_.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message
            .Should().Contain("11 characters and the limit is 10");
        noSummary.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badDay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        longBody.StatusCode.Should().Be(HttpStatusCode.OK, "nothing caps what is kept");
    }

    [Fact]
    public async Task A_shared_entry_carries_its_day_and_whether_every_turn_reads_it()
    {
        await using var fx = new HarnessFixture();

        var put = await PutAsync(fx, "flight", new MemoryWrite
        {
            Summary = "Flight FR1234 to Lisbon.", Body = "Gate B12.", Until = "2000-01-01", Always = false,
        });

        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = (await ListAsync(fx)).Memories.Should().ContainSingle().Subject;
        entry.Until.Should().Be("2000-01-01");
        entry.Expired.Should().BeTrue();
        entry.Always.Should().BeFalse();
    }

    [Fact]
    public async Task The_limits_are_read_from_the_harness()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Memory:MaxSummaryLength"] = "77" });
        using var client = fx.Client();

        var limits = await client.GetFromJsonAsync(HarnessRoutes.MemoryLimits, AgentContractsJsonContext.Default.MemoryLimits);

        limits!.MaxSummaryLength.Should().Be(77);
    }

    // ---- in a turn ----------------------------------------------------------------------------

    [Fact]
    public async Task The_memory_block_carries_the_agents_own_saved_lines_newest_first_and_dated()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "older", new MemoryWrite { Summary = "Likes Factorio." });
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await PutAsync(fx, "newer", new MemoryWrite { Summary = "Plays Fridays." });
        await PutAsync(fx, "film-night", new MemoryWrite { Summary = "Watches comedies." }, plugin: "movies");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var messages = fx.Scheduler.Requests.Single().Messages;
        messages[^1].Content.Should().NotContain("Factorio");
        var block = messages[1].Content;
        block.Should().StartWith("<memory>\nEach line below is a memory of something important about the person, saved in an earlier "
                + "conversation with the 'remember' tool. The date after a line is the day it was saved: newer lines come first, and an "
                + "older line may no longer hold. Use a line when it bears on the request. If the person says a line is wrong, remove "
                + "it with the 'forget' tool.\n")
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
        block.Should().Contain($"{20 - listed} more are not listed here; the 'recall' tool searches them too.");
    }

    [Fact]
    public async Task Shared_entries_past_the_share_are_counted_and_not_named()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryIndexShare"] = "0.00002" });
        await PutAsync(fx, "fact", new MemoryWrite { Summary = "Lives in Girona." });
        for (var i = 0; i < 3; i++)
            await PutAsync(fx, $"shared-{i}", new MemoryWrite { Summary = $"Ticket number {i}.", Body = $"Seat {i}.", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        block.Should().Contain("- Lives in Girona.").And.NotContain("Each title below").And.NotContain("Ticket number");
        block.Should().Contain("- 3 more are not listed here; the 'recall' tool searches them too.");
    }

    [Fact]
    public async Task The_block_shows_what_every_turn_reads_and_names_the_rest_for_recall()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "fact", new MemoryWrite { Summary = "Lives in Girona." });
        await PutAsync(fx, "shared", new MemoryWrite { Summary = "Boarding pass FR1234.", Body = "Gate B12.", Always = false });
        await PutAsync(fx, "trip", new MemoryWrite { Summary = "Lisbon hotel booking.", Until = "2000-01-01", Always = false });
        await PutAsync(fx, "past", new MemoryWrite { Summary = "Car in the garage.", Until = "2000-01-01" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        block.Should().Contain("- Lives in Girona.").And.NotContain("Gate B12").And.NotContain("hotel").And.NotContain("garage");
        block.Should().Contain("read it with the 'recall' tool.\n- Boarding pass FR1234.\n");
        block.Should().Contain("- 2 more are not listed here; the 'recall' tool searches them too.");
    }

    [Fact]
    public async Task Recall_finds_an_entry_the_block_does_not_show_and_reads_it_whole()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "boarding", new MemoryWrite
        {
            Summary = "Boarding pass, Barcelona to Lisbon.", Body = "Flight FR1234\nGate B12\nBoards 06:40", Always = false,
        });
        await PutAsync(fx, "old-trip", new MemoryWrite { Summary = "Lisbon hotel booking.", Until = "2000-01-01", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"lisbon gate"}""")),
            Steps.Call(("recall", """{"query":"boarding"}""")),
            Steps.Call(("recall", """{"query":"nothing-like-it"}""")),
            Steps.Say("Gate B12."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain("tool.called", "the harness runs recall itself");
        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().StartWith("2 saved entries match; to see all of one, call the 'recall' tool again with its key as the query:\n- key boarding: Boarding pass, Barcelona to Lisbon.");
        results[0].IndexOf("key old-trip", StringComparison.Ordinal).Should().BeGreaterThan(results[0].IndexOf("key boarding", StringComparison.Ordinal),
            "an expired entry ranks after one that holds");
        results[0].Should().Contain("EXPIRED 2000-01-01");
        results[1].Should().StartWith("key boarding: Boarding pass, Barcelona to Lisbon. (saved ")
            .And.Contain("Flight FR1234\nGate B12\nBoards 06:40\n")
            .And.EndWith("Where an entry disagrees with <person>, <person> is right.");
        results[0].Should().EndWith("Where an entry disagrees with <person>, <person> is right.");
        results[2].Should().StartWith("No saved entry holds the words \"nothing-like-it\". The search by meaning did not run", "this host embeds nothing");
    }

    [Fact]
    public async Task Forgetting_an_entry_rewrites_the_recall_results_that_showed_it_and_no_other()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "pin", new MemoryWrite { Summary = "Bank card PIN 4321.", Always = false });
        await PutAsync(fx, "gate", new MemoryWrite { Summary = "Gate B12 for the Lisbon flight.", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"pin"}""")),
            Steps.Call(("recall", """{"query":"gate"}""")),
            Steps.Say("Noted."));
        await using (var stream = await fx.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "pin"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
        var recalls = history.Entries.Single().Turn!.Tools.Where(t => t.Tool == "recall").Select(t => t.Summary).ToList();
        recalls[0].Should().Be("A memory entry stood here; the person has since had it forgotten.");
        recalls[1].Should().Contain("Gate B12", "a result that showed only another entry stays as it was");
        System.Text.Json.JsonSerializer.Serialize(history, AgentContractsJsonContext.Default.ConversationHistory).Should().NotContain("4321");
    }

    // What the model reads of the conversation's messages at its next turn.
    private static async Task<string> ReadAsync(HarnessFixture fx, string hash, string conversation = "c1")
    {
        fx.Scheduler.Enqueue(Steps.Say("Welcome."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: Guid.NewGuid().ToString("N"), prompt: "Thanks a lot.", conversation: conversation))
            await stream.ReadToEndAsync();
        return string.Join("\n", fx.Scheduler.Requests.Last().Messages.Select(m => m.Content));
    }

    [Fact]
    public async Task Forgetting_an_entry_takes_it_from_beside_every_earlier_message_and_leaves_the_others()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "gate", new MemoryWrite { Summary = "The garden gate.", Body = "Its code is 4321.\nIt sticks in winter.", Always = false });
        await PutAsync(fx, "gate-key", new MemoryWrite { Summary = "The gate's spare key.", Body = "With the neighbour, key gate: blue tag.", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "How is the gate?"))
            await stream.ReadToEndAsync();
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m-2", prompt: "Is the garden locked?", conversation: "c2"))
            await stream.ReadToEndAsync();
        (await ReadAsync(fx, hash)).Should().Contain("Its code is 4321.").And.Contain("key gate-key: The gate's spare key.");

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "gate"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var read = await ReadAsync(fx, hash);
        read.Should().NotContain("4321").And.NotContain("The garden gate.").And.NotContain("sticks");
        read.Should().Contain("with its key.\n- key gate-key: The gate's spare key. (saved Friday 2026-10-09)\n  With the neighbour, key gate: blue tag.\n</system-reminder>");
        (await ReadAsync(fx, hash, "c2")).Should().NotContain("4321").And.NotContain("Saved entries", "nothing says that an entry stood there");
    }

    [Fact]
    public async Task An_entry_forgotten_while_a_turn_runs_leaves_the_turn_it_stood_beside()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "gate", new MemoryWrite { Summary = "The garden gate.", Body = "Its code is 4321.", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        // The assistant forgets it, asked by the message it stands beside.
        fx.Scheduler.Enqueue(Steps.Call(("forget", """{"text":"garden gate","quote":"Forget the code of the gate."}""")), Steps.Say("Forgotten."));
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "Forget the code of the gate."))
            await stream.ReadToEndAsync();
        fx.Scheduler.Requests.First().Messages[^1].Content.Should().Contain("4321");
        (await ReadAsync(fx, hash)).Should().NotContain("4321");

        // The person forgets it on the page, before the model has answered anything.
        await PutAsync(fx, "shed", new MemoryWrite { Summary = "The shed.", Body = "Its code is 8765.", Always = false });
        var forgotten = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(forgotten.Task, "Fine."));
        var asked = fx.Scheduler.Requests.Count;
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m-3", prompt: "How is the shed?", conversation: "c3"))
        {
            await fx.Scheduler.WaitForRequestsAsync(asked + 1);
            using var client = fx.Client();
            (await client.DeleteAsync(HarnessRoutes.Memory(Una, "shed"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
            forgotten.SetResult();
            await stream.ReadToEndAsync();
        }

        fx.Scheduler.Requests.Last().Messages[^1].Content.Should().Contain("8765");
        (await ReadAsync(fx, hash, "c3")).Should().NotContain("8765");
    }

    // A PNG of one pixel, enough for the upload to take it as a picture.
    private static readonly byte[] Picture =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 3, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 0, 0, 0, 0,
        0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0,
    ];

    private static async Task<string> UploadAsync(HarnessFixture fx, byte[] bytes, string name, string subject = Una)
    {
        var response = await fx.Client("kgsm").PostAsync(
            $"/people/{subject}/attachments?name={Uri.EscapeDataString(name)}", new ByteArrayContent(bytes));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!.Id;
    }

    [Fact]
    public async Task A_shared_picture_is_kept_with_its_entry_read_back_by_id_and_shown_to_the_model_by_recall()
    {
        await using var fx = new HarnessFixture();
        var upload = await UploadAsync(fx, Picture, "boarding.png");

        var put = await PutAsync(fx, "boarding", new MemoryWrite { Summary = "Boarding pass.", Always = false, Attachments = [upload] });

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var file = (await ListAsync(fx)).Memories.Single().Files.Should().ContainSingle().Subject;
        file.Kind.Should().Be("image");
        file.Name.Should().Be("boarding.png");
        using var client = fx.Client();
        (await client.GetByteArrayAsync(HarnessRoutes.MemoryFile(Una, "boarding", file.Id))).Should().Equal(Picture);
        (await client.GetAsync(HarnessRoutes.MemoryFile(Una, "boarding", "nope"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A rewrite that names no files keeps the ones the entry has.
        await PutAsync(fx, "boarding", new MemoryWrite { Summary = "Boarding pass, FR1234.", Always = false });
        (await ListAsync(fx)).Memories.Single().Files.Should().ContainSingle();

        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"boarding"}""")), Steps.Say("Gate B12."));
        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.success").Str("text").Should().Contain("Its picture is attached below for this turn.");
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle()
            .Which.Bytes.Should().Equal(Picture);
    }

    [Fact]
    public async Task Reading_a_shared_picture_writes_its_text_and_what_it_is_and_keeps_it_one_entry()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        var upload = await UploadAsync(fx, Picture, "pass.png");
        await PutAsync(fx, "pass", new MemoryWrite { Summary = "Picture from Gallery, 5 Dec 09:14", Always = false, Attachments = [upload] });
        (await ListAsync(fx)).Memories.Single().Read.Should().BeFalse();
        fx.Scheduler.Enqueue(Steps.Say("RYANAIR\nFlight FR1234\nGate B12\nIt is: a boarding pass."));

        using var client = fx.Client();
        var response = await client.PostAsync(HarnessRoutes.Memory(Una, "pass") + "/read", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var read = (await ListAsync(fx)).Memories.Single();
        read.Body.Should().Be("RYANAIR\nFlight FR1234\nGate B12");
        read.Summary.Should().Be("a boarding pass");
        read.Read.Should().BeTrue();
        read.Files.Should().ContainSingle();
        var request = fx.Scheduler.Requests.Last();
        request.Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle();
        request.Tools.Should().BeNullOrEmpty();

        // Shared again, the same picture is still one entry: the hash is of what was shared, not of the reading.
        var again = await UploadAsync(fx, Picture, "pass-again.png");
        await PutAsync(fx, "pass-2", new MemoryWrite { Summary = "Picture again", Always = false, Attachments = [again] });
        (await ListAsync(fx)).Memories.Should().ContainSingle();
    }

    [Theory]
    [InlineData("A\nB\nIt is: a receipt.", "A\nB", "a receipt")]
    [InlineData("A\nit is: a menu\nB", "A\nB", "a menu")]
    [InlineData("A\nB", "A\nB", null)]
    public void A_reading_is_split_into_the_text_and_what_the_picture_is(string answer, string body, string? what)
    {
        var (gotBody, gotWhat, _) = TheKrystalShip.Harness.Person.MemoryReading.Split(answer);
        gotBody.Should().Be(body);
        gotWhat.Should().Be(what);
    }

    [Fact]
    public async Task The_same_thing_shared_again_moves_its_entry_up_rather_than_keeping_it_twice()
    {
        await using var fx = new HarnessFixture();
        var first = await UploadAsync(fx, Picture, "receipt.png");
        await PutAsync(fx, "receipt", new MemoryWrite { Summary = "Receipt.", Always = false, Attachments = [first] });
        await PutAsync(fx, "note", new MemoryWrite { Summary = "A note.", Body = "Something else." });
        await PutAsync(fx, "plain-one", new MemoryWrite { Summary = "Lives in Girona." });
        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await UploadAsync(fx, Picture, "receipt-again.png");

        var put = await PutAsync(fx, "receipt-2", new MemoryWrite { Summary = "Receipt again.", Always = false, Attachments = [again] });
        await PutAsync(fx, "plain-two", new MemoryWrite { Summary = "Works in Barcelona." });

        (await put.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.MemoryEntry))!.Key.Should().Be("receipt");
        var keys = (await ListAsync(fx)).Memories.Select(m => m.Key).ToList();
        keys.Should().BeEquivalentTo(["receipt", "note", "plain-one", "plain-two"], "a line with nothing behind it is never a duplicate");
        keys.IndexOf("receipt").Should().BeLessThan(keys.IndexOf("note"), "the entry shared again is the newest");
    }

    [Fact]
    public async Task A_file_must_be_the_persons_own_upload_and_forgetting_removes_it()
    {
        await using var fx = new HarnessFixture();
        var others = await UploadAsync(fx, Picture, "theirs.png", subject: "user-2");
        (await PutAsync(fx, "x", new MemoryWrite { Summary = "Not mine.", Attachments = [others] })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);

        var mine = await UploadAsync(fx, Picture, "mine.png");
        await PutAsync(fx, "mine", new MemoryWrite { Summary = "Mine.", Attachments = [mine] });
        var id = (await ListAsync(fx)).Memories.Single().Files.Single().Id;
        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.Memory(Una, "mine"));

        (await client.GetAsync(HarnessRoutes.MemoryFile(Una, "mine", id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Recall_reads_a_long_entry_a_share_of_the_window_at_a_time()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:RecallShare"] = "0.002" });
        var body = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"Line {i:000} of the insurance policy."));
        await PutAsync(fx, "policy", new MemoryWrite { Summary = "Car insurance policy.", Body = body, Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"policy"}""")),
            Steps.Call(("recall", """{"query":"policy","offset":399}""")),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().Contain("Line 001").And.NotContain("Line 400").And.MatchRegex(@"\[\d+ more lines: recall with this key and offset \d+\]\n");
        results[1].Should().Contain("Line 399").And.Contain("Line 400 of the insurance policy.\n").And.NotContain("more lines");
    }

    [Fact]
    public async Task A_kept_message_or_answer_names_its_conversation_and_turn_and_stays_the_persons()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Row H, seat 12."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m-seat", prompt: "which seat?", conversation: "c-film"))
        {
            var frames = await stream.ReadToEndAsync();
            var record = frames.Last().Long("recordId");

            (await PutAsync(fx, "seat", new MemoryWrite
            {
                Summary = "Row H, seat 12.", Always = false,
                From = new MemoryShare { Conversation = "c-film", RecordId = record, Kind = "answer" },
            })).StatusCode.Should().Be(HttpStatusCode.OK);
            await PutAsync(fx, "asked", new MemoryWrite
            {
                Summary = "which seat?", From = new MemoryShare { Conversation = "c-film", RecordId = record, Kind = "message" },
            });
            (await PutAsync(fx, "nowhere", new MemoryWrite
            {
                Summary = "x", From = new MemoryShare { Conversation = "c-other", RecordId = record, Kind = "message" },
            })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "that conversation holds no such turn");

            var entries = (await ListAsync(fx)).Memories.ToDictionary(m => m.Key);
            entries["seat"].Should().Match<MemoryEntry>(m => m.Source == "person" && m.Conversation == "c-film");
            entries["seat"].From!.Should().Match<MemorySourceInfo>(f => f.Kind == "answer" && f.RecordId == record && f.MessageId == null);
            entries["asked"].From!.Should().Match<MemorySourceInfo>(f => f.Kind == "message" && f.MessageId == "m-seat");
        }
    }

    [Fact]
    public async Task Correcting_an_entry_keeps_where_it_came_from_its_reading_and_the_day_proposed()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        var upload = await UploadAsync(fx, Picture, "ticket.png");
        await PutAsync(fx, "ticket", new MemoryWrite
        {
            Summary = "The picture you sent", Always = false, Attachments = [upload],
            From = new MemoryShare { Conversation = "c-film", Kind = "message" },
        });
        fx.Scheduler.Enqueue(Steps.Say("CINES ALBENIZ\nLUNES 14/12/2026 20:30\nIt is: a cinema ticket."));
        using (var client = fx.Client())
            (await client.PostAsync(HarnessRoutes.Memory(Una, "ticket") + "/read", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var read = (await ListAsync(fx)).Memories.Single();

        await PutAsync(fx, "ticket", new MemoryWrite { Summary = "Cinema ticket, Dune", Body = read.Body + "\nSeat H12", Always = false });

        var corrected = (await ListAsync(fx)).Memories.Single();
        corrected.Should().Match<MemoryEntry>(m =>
            m.Summary == "Cinema ticket, Dune" && m.Read && m.Source == "person" && m.Conversation == "c-film"
            && m.Files.Count == 1 && m.ProposedDay == read.ProposedDay);
        corrected.From!.Kind.Should().Be("message");
    }

    [Fact]
    public async Task A_write_keeps_the_entrys_own_files_by_id_beside_a_new_upload_and_reads_again_only_when_they_change()
    {
        await using var fx = new HarnessFixture();
        var first = await UploadAsync(fx, Picture, "front.png");
        await PutAsync(fx, "ticket", new MemoryWrite { Summary = "Ticket", Always = false, Attachments = [first] });
        var own = (await ListAsync(fx)).Memories.Single().Files.Single().Id;

        await PutAsync(fx, "ticket", new MemoryWrite { Summary = "Ticket, front", Always = false, Attachments = [own] });
        (await ListAsync(fx)).Memories.Single().Files.Select(f => f.Id).Should().Equal([own]);

        var second = await UploadAsync(fx, [.. Picture, 0], "back.png");
        await PutAsync(fx, "ticket", new MemoryWrite { Summary = "Ticket, both sides", Always = false, Attachments = [own, second] });

        var entry = (await ListAsync(fx)).Memories.Single();
        entry.Files.Select(f => f.Name).Should().Equal(["front.png", "back.png"]);
        entry.Read.Should().BeFalse("a picture was added, which is read with the rest");
        using var client = fx.Client();
        (await client.GetAsync(HarnessRoutes.MemoryFile(Una, "ticket", own))).StatusCode.Should().Be(HttpStatusCode.OK);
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
