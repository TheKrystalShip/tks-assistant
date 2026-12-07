using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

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
        HarnessFixture fx, string key, string heading, string text, string? subject, bool draft = false, string? attribution = Attribution) =>
        fx.Services.GetRequiredService<IMemoryStore>().WriteAsync(
            MemoryOwners.Knowledge,
            new MemoryRecord(key, heading, text, fx.Clock.GetUtcNow(), null, "kgsm", Always: false)
            {
                Knowledge = new KnowledgeInfo(
                    draft, subject, "Troubleshooting", new KnowledgeSource("Troubleshooting", "https://example.org/guide", "CC BY-NC-SA 3.0", attribution),
                    draft ? "wu-seed" : null, null, false, null, draft ? null : fx.Clock.GetUtcNow(), KnowledgeWriters.Person)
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

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: "c-" + id);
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
        await using var fx = new HarnessFixture();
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

        // Taking a draft out keeps it a draft and keeps its text.
        var out1 = await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite { Heading = "Valheim: server lags", Text = "Edited.", Out = true });
        var edited = (await out1.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeSection))!;
        (edited.Draft, edited.Out, edited.Text, edited.WrittenBy).Should().Be((true, true, "Edited.", "assistant"));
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
        await using var fx = new HarnessFixture();
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "valheim-server"), new MemoryWrite { Summary = "Valheim server: Una's world is Midgard", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Open the game port.", "Valheim");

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
        await using var fx = new HarnessFixture();
        for (var i = 1; i <= 4; i++)
            await SeedAsync(fx, $"kn-valheim-{i}", $"Valheim: joining {i}", $"Joining step {i}.", "Valheim");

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
        public string? Model => "same";

        public Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken) =>
            Task.FromResult<TextEmbedding?>(new TextEmbedding("same", [1f, 0f]));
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
    public async Task A_subjects_notes_are_read_whole_in_their_order_narrowed_by_about_and_a_subject_with_none_says_which_there_are()
    {
        await using var fx = new HarnessFixture();
        await SeedAsync(fx, "kn-valheim-runs", "Valheim: how it runs on this machine", "Ports 2456 to 2458, UDP.", "Valheim");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SeedAsync(fx, "kn-valheim-join", "Valheim: friends cannot join", "Forward the UDP ports.", "Valheim");
        await SeedAsync(fx, "kn-valheim-draft", "Valheim: a draft", "Not confirmed.", "Valheim", draft: true);
        await SeedAsync(fx, "kn-factorio-join", "Factorio: friends cannot join", "Forward 34197.", "Factorio");
        var reader = new KnowledgeReader(fx.Services.GetRequiredService<IMemoryStore>(), "kgsm");

        var all = await reader.NotesAsync("valheim", null, CancellationToken.None);
        var join = await reader.NotesAsync("Valheim: Dedicated", "join", CancellationToken.None);
        var none = await reader.NotesAsync("Core Keeper", null, CancellationToken.None);

        all.Shown.Should().Be(2);
        all.Text.Should().StartWith("## Valheim: how it runs on this machine\nPorts 2456 to 2458, UDP.\n(" + Attribution + ")")
            .And.Contain("## Valheim: friends cannot join\nForward the UDP ports.").And.NotContain("Not confirmed.").And.NotContain("34197");
        (join.Shown, join.Text.Contains("Ports 2456", StringComparison.Ordinal)).Should().Be((1, false));
        none.Should().Be(new KnowledgeNotes("There are no reference notes on \"Core Keeper\". The notes cover: Factorio, Valheim.", 0));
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
