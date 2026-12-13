using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The agent's knowledge: sections kept under the reserved owner, written as drafts by the model and confirmed by people.</summary>
public class KnowledgeTests
{
    private const string Attribution = "From the Valheim wiki, CC BY-NC-SA 3.0";

    private static PluginProfile Writer() => Profiles.Kgsm() with
    {
        Skills =
        [
            new ProfileSkill
            {
                Name = "write-up",
                Description = "Turns a source into reference notes.",
                Body = "Write the source up as sections.",
                AllowedTools = [WriteKnowledgeTool.Name],
            },
        ],
    };

    private static async Task<HttpResponseMessage> PutAsync(HarnessFixture fx, string key, KnowledgeWrite write)
    {
        using var client = fx.Client();
        return await client.PutAsJsonAsync(HarnessRoutes.KnowledgeEntry(key), write, AgentContractsJsonContext.Default.KnowledgeWrite);
    }

    private static async Task<KnowledgeList> ListAsync(HarnessFixture fx, string? plugin = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(plugin);
        return (await client.GetFromJsonAsync(HarnessRoutes.Knowledge, AgentContractsJsonContext.Default.KnowledgeList))!;
    }

    private static async Task<KnowledgeDrafts> DraftsAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.KnowledgeDraftList, AgentContractsJsonContext.Default.KnowledgeDrafts))!;
    }

    private static Task SeedAsync(
        HarnessFixture fx, string key, string heading, string text, string? subject, bool draft = false, string? attribution = Attribution,
        string? kind = null) =>
        fx.Services.GetRequiredService<IMemoryStore>().WriteAsync(
            MemoryOwners.Knowledge,
            new MemoryRecord(key, heading, text, fx.Clock.GetUtcNow(), null, "kgsm", Always: false)
            {
                Knowledge = new KnowledgeInfo(
                    draft, subject, "Troubleshooting", new KnowledgeSource("Troubleshooting", "https://example.org/guide", "CC BY-NC-SA 3.0", attribution),
                    draft ? "wu-seed" : null, null, false, null, draft ? null : fx.Clock.GetUtcNow(), KnowledgeWriters.Person, kind)
            });

    private static async Task<List<Frame>> TurnAsync(
        HarnessFixture fx, PluginProfile profile, bool mayKeep, params ModelStep[] steps)
    {
        var hash = await fx.RegisterAsync(profile);
        fx.Scheduler.Enqueue(steps);
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, conversation: "c-" + id, shape: r => r.MayKeepKnowledge = mayKeep);
        return await stream.ReadToEndAsync();
    }

    // One write_knowledge call: one section of a source, as the model writes it.
    private static (string Tool, string Json) Section(
        string heading, string text, string? differsFrom = null, string title = "Valheim troubleshooting", string subject = "Valheim") =>
        (WriteKnowledgeTool.Name,
            $$"""{"source_title":"{{title}}","subject":"{{subject}}","source_address":"https://example.org/valheim","licence":"CC BY-NC-SA 3.0","attribution":"{{Attribution}}","left_out":"The manual install steps.","heading":"{{heading}}","text":"{{text}}"{{(differsFrom is null ? "" : $",\"differs_from\":\"{differsFrom}\"")}}}""");

    private static readonly (string Tool, string Json)[] TwoSections =
        [Section("Valheim: friends cannot join", "Open the game port."), Section("Valheim: server lags", "Lower the world size.")];

    // A harness whose embedding model places a text by the topics it names: texts that share a topic are near each
    // other, and a text that names none is near nothing.
    private static HarnessFixture Meaning(params string[] topics) => new(configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(new TopicEmbedder(topics));
    });

    private static async Task EmbedAsync(HarnessFixture fx) =>
        (await fx.Services.GetRequiredService<LocalHarness>().EmbedKnowledgeAsync("kgsm", 64, CancellationToken.None)).Value!.Waiting.Should().Be(0);

    private sealed class TopicEmbedder(string[] topics) : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-topics";

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(Vector)]);

        private float[] Vector(string text)
        {
            var vector = new float[768];
            for (var i = 0; i < topics.Length; i++)
                vector[i] = text.Contains(topics[i], StringComparison.OrdinalIgnoreCase) ? 1f : 0f;
            if (vector.All(v => v == 0f))
                vector[topics.Length] = 1f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }
    }

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt, string? conversation = null)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: conversation ?? "c-" + id);
        await stream.ReadToEndAsync();
        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    [Fact]
    public async Task A_section_a_person_writes_is_confirmed_and_listed_by_group_then_heading()
    {
        await using var fx = new HarnessFixture();

        var put = await PutAsync(fx, "kn-valheim-lag", new KnowledgeWrite
        {
            Heading = "Valheim: server lags", Text = "Lower the world size.", Subject = "Valheim",
            Source = new KnowledgeSourceInfo { Title = "Valheim troubleshooting", Attribution = Attribution },
        });
        await PutAsync(fx, "kn-factorio-join", new KnowledgeWrite
        {
            Heading = "Factorio: friends cannot join", Text = "Forward port 34197.", Subject = "Factorio", Group = "Factorio troubleshooting",
        });
        await PutAsync(fx, "kn-valheim-join", new KnowledgeWrite
        {
            Heading = "Valheim: friends cannot join", Text = "Open the game port.", Subject = "Valheim", Group = "Valheim troubleshooting",
        });

        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var section = (await put.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (section.Draft, section.WrittenBy, section.Group).Should().Be((false, "person", "Valheim troubleshooting"));
        section.ConfirmedAt.Should().NotBeNull();

        var list = await ListAsync(fx);
        list.MaxWords.Should().Be(300);
        list.Sections.Select(s => s.Key).Should().Equal("kn-factorio-join", "kn-valheim-join", "kn-valheim-lag");
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_section_with_no_heading_over_three_hundred_words_or_a_key_that_is_not_kn_is_refused_with_its_reason()
    {
        await using var fx = new HarnessFixture();
        var long300 = string.Join(' ', Enumerable.Repeat("word", 301));
        var exact = string.Join(' ', Enumerable.Repeat("word", 300));

        var noHeading = await PutAsync(fx, "kn-a", new KnowledgeWrite { Heading = " ", Text = "Text." });
        var tooLong = await PutAsync(fx, "kn-b", new KnowledgeWrite { Heading = "Long", Text = long300 });
        var badKey = await PutAsync(fx, "Valheim_join", new KnowledgeWrite { Heading = "Join", Text = "Text." });
        var atLimit = await PutAsync(fx, "kn-c", new KnowledgeWrite { Heading = "Exactly", Text = exact });

        noHeading.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await tooLong.Content.ReadAsStringAsync()).Should().Contain("301 words and the most is 300");
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badKey.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        atLimit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListAsync(fx)).Sections.Select(s => s.Key).Should().Equal("kn-c");
    }

    [Fact]
    public async Task The_model_writes_one_write_up_of_drafts_keyed_by_subject_and_heading_that_the_list_does_not_hold()
    {
        await using var fx = new HarnessFixture();

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));

        frames.Where(f => f.Type == "tool.success" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")).Should().Equal(
            "Wrote the draft \"Valheim: friends cannot join\" into \"Valheim troubleshooting\", which holds 1 draft. No conversation uses them until someone who manages the notes confirms them.",
            "Wrote the draft \"Valheim: server lags\" into \"Valheim troubleshooting\", which holds 2 drafts. No conversation uses them until someone who manages the notes confirms them.");
        (await ListAsync(fx)).Sections.Should().BeEmpty();
        var writeUp = (await DraftsAsync(fx)).WriteUps.Should().ContainSingle().Subject;
        writeUp.Title.Should().Be("Valheim troubleshooting");
        writeUp.LeftOut.Should().Be("The manual install steps.");
        writeUp.Conversation.Should().StartWith("c-");
        writeUp.Source.Should().BeEquivalentTo(new KnowledgeSourceInfo
        {
            Title = "Valheim troubleshooting", Address = "https://example.org/valheim", Licence = "CC BY-NC-SA 3.0", Attribution = Attribution,
        });
        writeUp.Sections.Select(s => s.Key).Should().Equal("kn-valheim-friends-cannot-join", "kn-valheim-server-lags");
        writeUp.Sections.Should().OnlyContain(s => s.Draft && s.WrittenBy == "assistant" && s.WriteUp == writeUp.Id && s.Group == "Valheim troubleshooting");

        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        (await DraftsAsync(fx)).WriteUps.SelectMany(w => w.Sections).Select(s => s.Key).Should().Contain(
            ["kn-valheim-friends-cannot-join-2", "kn-valheim-server-lags-2"]);
    }

    [Fact]
    public async Task A_draft_is_not_searched_nor_beside_a_message_until_its_write_up_is_confirmed()
    {
        await using var fx = Meaning("join");
        await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        var writeUp = (await DraftsAsync(fx)).WriteUps.Single();

        (await MessageAsync(fx, "My friends cannot join my Valheim server")).Should().NotContain("Reference notes");

        using var client = fx.Client();
        var confirmed = await client.PostAsync(HarnessRoutes.KnowledgeWriteUpConfirm(writeUp.Id), null);
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await confirmed.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeList))!.Sections
            .Select(s => s.Key).Should().Equal("kn-valheim-friends-cannot-join", "kn-valheim-server-lags");
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
        await EmbedAsync(fx);

        var message = await MessageAsync(fx, "My friends cannot join my Valheim server");
        message.Should().Contain(
            TheKrystalShip.Harness.Person.MemoryMatches.KnowledgeLead + "\n"
            + "- Valheim: friends cannot join\n  Open the game port.\n  (" + Attribution + ")");
        message.Should().NotContain("Saved entries");
    }

    [Fact]
    public async Task Confirming_a_write_up_drops_the_sections_taken_out_and_discarding_drops_them_all()
    {
        await using var fx = new HarnessFixture();
        await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("Valheim: crashes", "Update the game.", title: "Other")),
            Steps.Say("Done."));
        var writeUps = (await DraftsAsync(fx)).WriteUps;
        var first = writeUps.Single(w => w.Title == "Valheim troubleshooting");
        var second = writeUps.Single(w => w.Title == "Other");

        // Taking a draft out keeps it a draft, and the model's as long as its words are.
        var out1 = await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite { Heading = "Valheim: server lags", Text = "Lower the world size.", Out = true });
        var taken = (await out1.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (taken.Draft, taken.Out, taken.WrittenBy).Should().Be((true, true, "assistant"));
        var out2 = await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite { Heading = "Valheim: server lags", Text = "Edited." });
        var edited = (await out2.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (edited.Draft, edited.Out, edited.Text, edited.WrittenBy).Should().Be((true, true, "Edited.", "person"));
        (await ListAsync(fx)).Sections.Should().BeEmpty("an edit made during a review stays a draft");

        using var client = fx.Client();
        (await client.PostAsync(HarnessRoutes.KnowledgeWriteUpConfirm(first.Id), null)).EnsureSuccessStatusCode();
        (await ListAsync(fx)).Sections.Select(s => s.Key).Should().Equal("kn-valheim-friends-cannot-join");
        (await client.DeleteAsync(HarnessRoutes.KnowledgeWriteUpPath(second.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
        (await ListAsync(fx)).Sections.Should().ContainSingle();
        (await client.PostAsync(HarnessRoutes.KnowledgeWriteUpConfirm("wu-nothing"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_section_is_removed_by_its_key_and_the_agents_knowledge_is_its_own()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "kn-a", new KnowledgeWrite { Heading = "A", Text = "Text." });

        (await ListAsync(fx, HarnessFixture.MoviesKey)).Sections.Should().BeEmpty();
        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.KnowledgeEntry("kn-a"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(HarnessRoutes.KnowledgeEntry("kn-a"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(fx)).Sections.Should().BeEmpty();
    }

    [Fact]
    public async Task A_section_over_the_cap_with_no_heading_or_a_differs_from_naming_nothing_writes_nothing()
    {
        await using var fx = new HarnessFixture();
        var tooLong = string.Join(' ', Enumerable.Repeat("word", 301));

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("Valheim: long", tooLong)),
            Steps.Call(Section("", "No heading.")),
            Steps.Call(Section("Valheim: x", "Text.", "kn-nothing")),
            Steps.Say("Done."));

        var failures = frames.Where(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")!).ToList();
        failures.Should().HaveCount(3);
        failures[0].Should().Contain("301 words and the most is 300");
        failures[1].Should().Contain("needs a heading");
        failures[2].Should().Contain("differs_from names kn-nothing, which is no confirmed section");
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_heading_the_notes_or_the_write_up_already_hold_is_refused_naming_its_key()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "kn-valheim-join", new KnowledgeWrite { Heading = "Valheim: friends cannot join", Text = "Open the port.", Subject = "Valheim" });

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("valheim: Friends cannot join", "Forward two ports.")),
            Steps.Call(Section("Valheim: server lags", "Lower the world size.")),
            Steps.Call(Section("Valheim: server lags", "Lower it again.")),
            Steps.Say("Done."));

        var failures = frames.Where(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")!).ToList();
        failures[0].Should().Contain("The notes already hold \"Valheim: friends cannot join\" (kn-valheim-join)");
        failures[1].Should().Contain("This write-up already holds \"Valheim: server lags\" (kn-valheim-server-lags)");
        (await DraftsAsync(fx)).WriteUps.Single().Sections.Select(s => s.Text).Should().Equal("Lower the world size.");
    }

    [Fact]
    public async Task A_draft_that_differs_from_a_confirmed_section_says_which()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "kn-valheim-join", new KnowledgeWrite { Heading = "Valheim: friends cannot join", Text = "Open the port.", Subject = "Valheim" });

        await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("Valheim: joining fails", "Forward two ports.", "kn-valheim-join")),
            Steps.Say("Done."));

        (await DraftsAsync(fx)).WriteUps.Single().Sections.Single().Differs.Should().Be("kn-valheim-join");
        (await ListAsync(fx)).Sections.Single().Text.Should().Be("Open the port.", "the model never changes a confirmed section");
    }

    [Fact]
    public async Task Writing_knowledge_is_refused_naming_the_permission_when_the_person_lacks_it()
    {
        await using var fx = new HarnessFixture();

        var frames = await TurnAsync(
            fx, Writer(), false, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));

        frames.Where(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Should().HaveCount(2)
            .And.AllSatisfy(f => f.Str("text").Should().EndWith(WriteKnowledgeTool.Refused));
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
    }

    [Fact]
    public async Task The_tool_is_offered_only_where_a_skill_names_it_and_the_tools_of_every_request_are_the_same()
    {
        await using var fx = new HarnessFixture();
        await TurnAsync(fx, Profiles.Kgsm(), true, Steps.Say("One."));
        var without = fx.Scheduler.Requests.ToArray();
        fx.Scheduler.Requests.Clear();
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        var with = fx.Scheduler.Requests.ToArray();

        without.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().NotContain(WriteKnowledgeTool.Name));
        var declared = with[0].Tools!.Select(t => t.Name).ToList();
        declared.Should().Contain(WriteKnowledgeTool.Name);
        with.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().Equal(declared), "no request changes the tools");
        with[0].Tools!.Single(t => t.Name == WriteKnowledgeTool.Name).Description.Should().StartWith(
            "Writes one section into this assistant's reference notes as a draft, which someone who manages the notes reads and confirms");
    }

    [Fact]
    public async Task A_call_before_the_skill_is_loaded_is_refused_to_load_it_first()
    {
        await using var fx = new HarnessFixture();

        var frames = await TurnAsync(fx, Writer(), true, Steps.Call(TwoSections[0]), Steps.Say("Done."));

        frames.Single(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Str("text").Should().Contain("write-up");
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_knowledge_match_is_marked_in_memory_used_and_stands_after_the_persons_own_matches()
    {
        await using var fx = Meaning("join");
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "valheim-server"), new MemoryWrite { Summary = "Valheim server: Una's world is Midgard", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Open the game port.", "Valheim");
        await EmbedAsync(fx);

        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var stream = await fx.OpenTurnAsync(hash, prompt: "Friends cannot join my Valheim server");
        var frames = await stream.ReadToEndAsync();

        var used = frames.Single(f => f.Type == "memory.used").Data.GetProperty("entries").EnumerateArray().ToList();
        used.Select(e => (e.GetProperty("key").GetString(), e.TryGetProperty("knowledge", out var k) && k.GetBoolean())).Should().Equal(
            ("valheim-server", false), ("kn-valheim-join", true));
        var message = fx.Scheduler.Requests.Last().Messages[^1].Content;
        message.IndexOf("Saved entries", StringComparison.Ordinal).Should().BeLessThan(message.IndexOf("Reference notes", StringComparison.Ordinal));

        using var history = fx.Client();
        var read = await history.GetFromJsonAsync(
            HarnessRoutes.Conversation("user-1", "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        read!.Entries.Single(e => e.Turn is not null).Turn!.Memories.Should().Contain(m => m.Key == "kn-valheim-join" && m.Knowledge == true);
    }

    [Fact]
    public async Task The_limit_of_knowledge_sections_is_its_own()
    {
        await using var fx = Meaning("join");
        for (var i = 1; i <= 4; i++)
            await SeedAsync(fx, $"kn-valheim-{i}", $"Valheim: joining the server fails {i}", $"Joining step {i}.", "Valheim");
        await EmbedAsync(fx);

        var message = await MessageAsync(fx, "Joining my Valheim server fails");

        message.Split("\n- Valheim: joining").Length.Should().Be(3, "two sections beside a message");
    }

    [Fact]
    public async Task Recall_lists_a_note_after_the_persons_entries_and_reads_it_whole_by_its_key_and_forget_refuses_it()
    {
        await using var fx = new HarnessFixture();
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "valheim-server"), new MemoryWrite { Summary = "Valheim world is Midgard", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Open the game port.\nThen restart.", "Valheim");
        await SeedAsync(fx, "kn-draft", "Valheim: a draft", "Not yet.", "Valheim", draft: true);

        var frames = await TurnAsync(
            fx, Profiles.Kgsm(), false,
            Steps.Call(("recall", """{"query":"valheim"}""")),
            Steps.Call(("recall", """{"query":"kn-valheim-join"}""")),
            Steps.Call(("recall", """{"query":"kn-draft"}""")),
            Steps.Call(("forget", """{"text":"kn-valheim-join"}""")),
            Steps.Say("Done."));

        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().Contain("- key valheim-server: Valheim world is Midgard");
        results[0].Should().Contain("- key kn-valheim-join: Valheim: friends cannot join (reference note)");
        results[0].IndexOf("valheim-server", StringComparison.Ordinal).Should().BeLessThan(results[0].IndexOf("kn-valheim-join", StringComparison.Ordinal));
        results[0].Should().NotContain("kn-draft");
        results[1].Should().Be(
            "key kn-valheim-join: Valheim: friends cannot join (reference note)\nOpen the game port.\nThen restart.\n(" + Attribution + ")");
        results[2].Should().StartWith("Nothing saved holds");
        frames.Single(f => f.Type == "tool.failed" && f.Str("tool") == "forget").Str("text").Should().EndWith(
            "That is one of this assistant's reference notes, not something saved for this person; it can't be forgotten here.");
        (await ListAsync(fx)).Sections.Should().ContainSingle();
    }

    [Fact]
    public async Task The_knowledge_belongs_to_no_person_the_memory_routes_and_the_reading_sweep_reach()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await SeedAsync(fx, "kn-a", "A", "Text.", "Valheim");
        using var client = fx.Client();

        (await client.GetAsync(HarnessRoutes.Memories(MemoryOwners.Knowledge))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(MemoryOwners.Knowledge, "x"), new MemoryWrite { Summary = "Mine." }, AgentContractsJsonContext.Default.MemoryWrite))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.DeleteAsync(HarnessRoutes.Memory(MemoryOwners.Knowledge, "kn-a"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ListAsync(fx)).Sections.Should().ContainSingle("the person's route never reaches the knowledge");

        // A picture the knowledge somehow held is no one's to read.
        var store = fx.Services.GetRequiredService<IMemoryStore>();
        await store.WriteWithFilesAsync(
            MemoryOwners.Knowledge,
            new MemoryRecord("kn-pic", "Pic", "", fx.Clock.GetUtcNow(), null, "kgsm", Always: false,
                Files: [new MemoryFile("f1", TurnAttachment.Image, "a.png", "image/png", 3)]),
            new Dictionary<string, byte[]> { ["f1"] = [1, 2, 3] });
        var sweep = fx.Services.GetRequiredService<Memory.MemoryReadingSweep>();
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(0);
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_naming_a_subject_gets_that_subjects_sections_though_another_scores_as_high()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(new SameMeaningEmbedder());
        });
        await SeedAsync(fx, "kn-factorio-join", "Factorio: friends cannot join", "Forward port 34197.", "Factorio");
        await SeedAsync(fx, "kn-minecraft-join", "Minecraft: friends cannot join", "Forward port 25565.", "Minecraft");
        await SeedAsync(fx, "kn-general", "Servers: friends cannot join", "Check the firewall.", null);
        (await fx.Services.GetRequiredService<LocalHarness>().EmbedKnowledgeAsync("kgsm", 32, CancellationToken.None)).Value!.Embedded.Should().Be(3);

        var named = await MessageAsync(fx, "Friends can't join my Factorio server");
        var unnamed = await MessageAsync(fx, "Friends can't join my server");

        named.Should().Contain("Factorio: friends cannot join").And.Contain("Servers: friends cannot join").And.NotContain("Minecraft");
        unnamed.Should().Contain("Reference notes");
        new[] { "Factorio", "Minecraft", "Servers" }.Count(h => unnamed.Contains($"- {h}: friends cannot join")).Should().Be(2, "no subject named leaves every section a candidate, limited to two");
    }

    // Places every text at the same point: whatever a section says, it scores as high as the right one.
    private sealed class SameMeaningEmbedder : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-same";

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => (float[])[1f, .. new float[767]])]);
    }

    [Fact]
    public async Task A_draft_is_not_embedded_until_it_is_confirmed()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(new SameMeaningEmbedder());
        });
        await SeedAsync(fx, "kn-a", "A: confirmed", "Text.", "A");
        await SeedAsync(fx, "kn-b", "B: draft", "Text.", "B", draft: true);

        var embedded = await fx.Services.GetRequiredService<LocalHarness>().EmbedKnowledgeAsync("kgsm", 32, CancellationToken.None);

        embedded.Value!.Should().Be(new MemoryEmbedding(1, 0));
    }

    [Fact]
    public async Task A_subjects_notes_are_read_whole_those_of_the_kind_asked_then_those_of_none_and_a_subject_with_none_says_which_there_are()
    {
        await using var fx = new HarnessFixture();
        await SeedAsync(fx, "kn-valheim-guide", "Valheim: a player is refused for a mod mismatch", "Match the mod versions.", "Valheim");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SeedAsync(fx, "kn-valheim-runs", "Valheim: how it runs on this machine", "Ports 2456 to 2458, UDP.", "Valheim", kind: "trouble");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Forward the UDP ports.", "Valheim", kind: "trouble");
        await SeedAsync(fx, "kn-valheim-world", "Valheim: world", "The world's name is a launch argument.", "Valheim", kind: "settings");
        await SeedAsync(fx, "kn-valheim-draft", "Valheim: a draft", "Not confirmed.", "Valheim", draft: true);
        await SeedAsync(fx, "kn-factorio-join", "Factorio: friends cannot join", "Forward 34197.", "Factorio", kind: "trouble");
        var reader = new KnowledgeReader(fx.Services.GetRequiredService<IMemoryStore>(), "kgsm");

        var all = await reader.NotesAsync("valheim", null, CancellationToken.None);
        var trouble = await reader.NotesAsync("Valheim: Dedicated", "Trouble", CancellationToken.None);
        var settings = await reader.NotesAsync("Valheim", "settings", CancellationToken.None);
        var unknown = await reader.NotesAsync("Factorio", "settings", CancellationToken.None);
        var none = await reader.NotesAsync("Core Keeper", null, CancellationToken.None);

        all.Shown.Should().Be(4);
        all.Text.Should().NotContain("Not confirmed.").And.NotContain("34197");
        // The kind's own sections in the order they were written, then the one nobody has sorted.
        trouble.Shown.Should().Be(3);
        trouble.Text.Should().StartWith("## Valheim: how it runs on this machine\nPorts 2456 to 2458, UDP.\n(" + Attribution + ")")
            .And.Contain("## Valheim: friends cannot join\nForward the UDP ports.").And.NotContain("launch argument");
        trouble.Text.IndexOf("friends cannot join", StringComparison.Ordinal).Should().BeLessThan(trouble.Text.IndexOf("mod mismatch", StringComparison.Ordinal));
        (settings.Shown, settings.Text.Contains("launch argument", StringComparison.Ordinal), settings.Text.Contains("mod mismatch", StringComparison.Ordinal),
            settings.Text.Contains("Ports 2456", StringComparison.Ordinal)).Should().Be((2, true, true, false));
        unknown.Should().Be(new KnowledgeNotes("The notes on Factorio hold nothing of the kind \"settings\". Their kinds are: trouble.", 0));
        none.Should().Be(new KnowledgeNotes("There are no reference notes on \"Core Keeper\". The notes cover: Factorio, Valheim.", 0));
    }

    [Fact]
    public async Task A_note_stands_beside_a_message_by_its_meaning_and_never_by_a_word_they_share()
    {
        await using var fx = Meaning("whitelist", "locked out");
        await SeedAsync(
            fx, "kn-minecraft-whitelist", "Minecraft: the whitelist has no effect",
            "Names in the list do nothing while the servers file turns it off. Restart the server.", "Minecraft");
        await SeedAsync(fx, "kn-valheim-locked", "Valheim: everyone is locked out", "The permitted list has an entry.", "Valheim");
        await EmbedAsync(fx);

        (await MessageAsync(fx, "list my servers")).Should().NotContain("Reference notes");
        (await MessageAsync(fx, "restart the Minecraft server")).Should().NotContain("Reference notes");
        (await MessageAsync(fx, "we are all locked out")).Should().Contain("- Valheim: everyone is locked out").And.NotContain("whitelist");
    }

    [Fact]
    public async Task A_host_with_no_embedding_model_puts_no_note_beside_a_message()
    {
        await using var fx = new HarnessFixture();
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Open the game port.", "Valheim");

        (await MessageAsync(fx, "Friends cannot join my Valheim server")).Should().NotContain("Reference notes");
    }

    [Fact]
    public async Task A_section_beside_an_earlier_message_of_the_conversation_is_not_written_again_until_it_changes()
    {
        await using var fx = Meaning("join", "list");
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Open the game port.", "Valheim");
        await SeedAsync(fx, "kn-valheim-list", "Valheim: friends cannot see the server in the list", "Set it public.", "Valheim");
        await EmbedAsync(fx);

        var first = await MessageAsync(fx, "Friends cannot join my Valheim server", "c-same");
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await MessageAsync(fx, "My friends still cannot join", "c-same");
        var elsewhere = await MessageAsync(fx, "My friends still cannot join", "c-other");
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        (await PutAsync(fx, "kn-valheim-join", new KnowledgeWrite { Heading = "Valheim: friends cannot join", Text = "Open UDP 2456." })).EnsureSuccessStatusCode();
        await EmbedAsync(fx);
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        var third = await MessageAsync(fx, "Friends cannot join, again", "c-same");

        first.Should().Contain("- Valheim: friends cannot join\n  Open the game port.");
        second.Should().NotContain("Reference notes", "the section stands beside the first message");
        elsewhere.Should().Contain("- Valheim: friends cannot join");
        third.Should().Contain("- Valheim: friends cannot join\n  Open UDP 2456.").And.NotContain("Set it public.");
    }

    [Fact]
    public async Task A_figure_of_a_note_beside_an_earlier_message_is_one_the_turn_was_given()
    {
        await using var fx = Meaning("join");
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Forward UDP 24567 on the router.", "Valheim");
        await EmbedAsync(fx);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m-1", prompt: "Friends cannot join my Valheim server", conversation: "c-figures"))
            await first.ReadToEndAsync();

        // The note stands beside the first message and is not written out again; the reply quotes its figure after a call.
        fx.Scheduler.Enqueue([Steps.Call(("recall", """{"query":"qqqq"}""")), Steps.Say("Forward UDP 24567 on the router.")]);
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m-2", prompt: "They still cannot join", conversation: "c-figures");
        var frames = await second.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages[^1].Content.Should().NotContain("Reference notes");
        frames.Should().NotContain(f => f.Type == "text.reset");
        frames.Single(f => f.Type == "turn.final").Str("text").Should().Be("Forward UDP 24567 on the router.");
    }

    [Fact]
    public async Task A_subjects_section_is_found_by_meaning_however_many_of_another_subjects_score_as_high()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(new SameMeaningEmbedder());
        });
        for (var i = 1; i <= 30; i++)
            await SeedAsync(fx, $"kn-minecraft-{i:00}", $"Minecraft: trouble {i}", "Text.", "Minecraft");
        await SeedAsync(fx, "kn-terraria-crash", "Terraria: the world will not load", "Restore the backup.", "Terraria");
        (await fx.Services.GetRequiredService<LocalHarness>().EmbedKnowledgeAsync("kgsm", 64, CancellationToken.None)).Value!.Embedded.Should().Be(31);

        (await MessageAsync(fx, "Terraria is broken")).Should().Contain("- Terraria: the world will not load").And.NotContain("Minecraft");
    }

    [Fact]
    public async Task A_person_sets_and_clears_a_sections_subject_and_kind_and_a_source_with_no_title_takes_the_group()
    {
        await using var fx = new HarnessFixture();
        var written = await PutAsync(fx, "kn-valheim-ports", new KnowledgeWrite
        {
            Heading = "Valheim: ports to open", Text = "UDP 2456 to 2458.", Subject = "Valheim", Kind = " Trouble ", Create = true,
            Source = new KnowledgeSourceInfo { Address = "https://example.org/ports", Licence = "CC BY-SA 4.0" },
        });
        var section = (await written.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (section.Subject, section.Kind, section.Group, section.Source!.Title, section.Source.Address).Should().Be(
            ("Valheim", "trouble", "Valheim", "Valheim", "https://example.org/ports"));

        // Absent keeps, empty clears.
        var kept = await PutAsync(fx, "kn-valheim-ports", new KnowledgeWrite { Heading = "Valheim: ports to open", Text = "UDP 2456 to 2458." });
        var same = (await kept.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (same.Subject, same.Kind).Should().Be(("Valheim", "trouble"));
        var cleared = await PutAsync(fx, "kn-valheim-ports", new KnowledgeWrite { Heading = "Valheim: ports to open", Text = "UDP 2456 to 2458.", Subject = "", Kind = "" });
        var bare = (await cleared.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (bare.Subject, bare.Kind, bare.Group).Should().Be((null, null, "Valheim"));

        var again = await PutAsync(fx, "kn-valheim-ports", new KnowledgeWrite { Heading = "Another", Text = "Text.", Create = true });
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await again.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error.Should().Be(HarnessErrors.Conflict);
        (await ListAsync(fx)).Sections.Single().Heading.Should().Be("Valheim: ports to open");
    }

    [Fact]
    public async Task The_source_a_draft_is_given_is_the_source_of_every_draft_of_its_write_up()
    {
        await using var fx = new HarnessFixture();
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));

        (await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite
        {
            Heading = "Valheim: server lags", Text = "Lower the world size.",
            Source = new KnowledgeSourceInfo { Title = "Valheim troubleshooting", Address = "https://example.org/valheim", Licence = "CC BY-SA 4.0", Attribution = Attribution },
        })).EnsureSuccessStatusCode();

        var writeUp = (await DraftsAsync(fx)).WriteUps.Single();
        writeUp.Source!.Licence.Should().Be("CC BY-SA 4.0");
        writeUp.Sections.Select(s => (s.Source!.Licence, s.WrittenBy)).Should().AllBeEquivalentTo(("CC BY-SA 4.0", "assistant"));
    }

    [Fact]
    public async Task Forget_removes_the_persons_own_entry_though_its_key_is_shaped_like_a_notes()
    {
        await using var fx = new HarnessFixture();
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "kn-95-masks"), new MemoryWrite { Summary = "KN-95 masks are in the hall drawer", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();

        var frames = await TurnAsync(fx, Profiles.Kgsm(), false, Steps.Call(("forget", """{"text":"kn-95-masks"}""")), Steps.Say("Done."));

        frames.Should().NotContain(f => f.Type == "tool.failed");
        using var read = fx.Client();
        (await read.GetFromJsonAsync(HarnessRoutes.Memories("user-1"), AgentContractsJsonContext.Default.MemoryList))!.Memories.Should().BeEmpty();
    }

    [Fact]
    public void Subjects_a_message_names_are_found_with_accents_and_case_folded_and_a_subject_of_several_words_needs_all_of_them_in_order()
    {
        string[] subjects = ["Factorio", "Minecraft", "Project Zomboid", "Core Keeper", "Terraria"];

        KnowledgeSubjects.Named("friends can't join my FACTORIO server", subjects).Should().Equal("Factorio");
        KnowledgeSubjects.Named("Factorio or minecraft?", subjects).Should().Equal("Factorio", "Minecraft");
        KnowledgeSubjects.Named("Is Project Zomboid down?", subjects).Should().Equal("Project Zomboid");
        KnowledgeSubjects.Named("my project is a zomboid fan", subjects).Should().BeEmpty("the words are not next to each other in order");
        KnowledgeSubjects.Named("the zomboid project", subjects).Should().BeEmpty();
        KnowledgeSubjects.Named("core is fine, keeper too", subjects).Should().BeEmpty();
        KnowledgeSubjects.Named("friends cannot join", subjects).Should().BeEmpty();
        KnowledgeSubjects.Named("¿Está caído el servidor de Terrária?", subjects).Should().Equal("Terraria");
        KnowledgeSubjects.Named("anything", []).Should().BeEmpty();
    }
}
