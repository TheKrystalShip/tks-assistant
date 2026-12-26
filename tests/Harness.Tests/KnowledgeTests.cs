using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The agent's knowledge: documents of the agent's folder that are searched beside a message and read by the model, and the
/// drafts the model writes and the host's operators confirm into them.
/// </summary>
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
        using var client = fx.OperatorClient();
        return await client.PutAsJsonAsync(HarnessRoutes.KnowledgeDraftOf(key), write, AgentContractsJsonContext.Default.KnowledgeWrite);
    }

    private static async Task<KnowledgeDrafts> DraftsAsync(HarnessFixture fx)
    {
        using var client = fx.OperatorClient();
        return (await client.GetFromJsonAsync(HarnessRoutes.KnowledgeDraftList, AgentContractsJsonContext.Default.KnowledgeDrafts))!;
    }

    private static async Task<KnowledgeEntryList> EntriesAsync(HarnessFixture fx, string path = "")
    {
        using var client = fx.OperatorClient();
        return (await client.GetFromJsonAsync(
            HarnessRoutes.KnowledgeEntries(KnowledgeSourceKinds.FolderId) + "?path=" + Uri.EscapeDataString(path), AgentContractsJsonContext.Default.KnowledgeEntryList))!;
    }

    // A document of the agent's folder, read and embedded as the runner does.
    private static async Task SeedAsync(
        HarnessFixture fx, string folder, string title, string text, string subject = "", string kind = "", string? credit = Attribution)
    {
        var written = await fx.Services.GetRequiredService<AgentKnowledge>().PutDocumentAsync(
            "kgsm",
            new KnowledgeDocumentFile(
                folder, title, text, subject, kind, credit is null ? null : new FileAttribution("Guide", "https://example.org/guide", "CC BY-NC-SA 3.0", credit), []),
            createFolder: true, CancellationToken.None);
        written.Refusal.Should().BeNull();
        await fx.RunKnowledgeAsync();
    }

    private static Task SeedNoteAsync(
        HarnessFixture fx, string subject, string heading, string text, string kind = "", string? credit = Attribution) =>
        SeedAsync(fx, subject.ToLowerInvariant(), $"{subject} {heading}", $"# {subject}\n\n## {heading}\n\n{text}\n", subject, kind, credit);

    private static async Task<List<Frame>> TurnAsync(
        HarnessFixture fx, PluginProfile profile, bool mayKeep, params ModelStep[] steps)
    {
        var hash = await fx.RegisterAsync(profile);
        fx.Scheduler.Enqueue(steps);
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, conversation: "c-" + id, shape: r => r.MayManageKnowledge = mayKeep);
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

    // Places every text at the same point: whatever a passage says, it scores as high as the right one.
    private sealed class SameMeaningEmbedder : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-same";

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => (float[])[1f, .. new float[767]])]);
    }

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt, string? conversation = null)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: conversation ?? "c-" + id);
        await stream.ReadToEndAsync();
        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    // ---- the drafts --------------------------------------------------------------------------

    [Fact]
    public async Task The_model_writes_one_write_up_of_drafts_keyed_by_subject_and_heading_that_the_folder_does_not_hold()
    {
        await using var fx = new HarnessFixture();

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));

        frames.Where(f => f.Type == "tool.success" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")).Should().Equal(
            "Wrote the draft \"Valheim: friends cannot join\" into \"Valheim troubleshooting\", which holds 1 draft. No conversation uses them until someone who manages the notes confirms them.",
            "Wrote the draft \"Valheim: server lags\" into \"Valheim troubleshooting\", which holds 2 drafts. No conversation uses them until someone who manages the notes confirms them.");
        (await EntriesAsync(fx)).Documents.Should().BeEmpty();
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
    public async Task Confirming_a_write_up_writes_one_markdown_document_with_its_labels_and_credit_and_a_draft_is_not_searched_before()
    {
        await using var fx = Meaning("join");
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        var writeUp = (await DraftsAsync(fx)).WriteUps.Single();
        await fx.RunKnowledgeAsync();

        (await MessageAsync(fx, "My friends cannot join my Valheim server")).Should().NotContain("Reference notes");

        using var client = fx.OperatorClient();
        var confirmed = await client.PostAsJsonAsync(
            HarnessRoutes.KnowledgeWriteUpConfirm(writeUp.Id), new KnowledgeConfirm { Folder = "" }, AgentContractsJsonContext.Default.KnowledgeConfirm);
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await confirmed.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.KnowledgeDocumentRow))!;
        row.Path.Should().Be("valheim-troubleshooting.md");
        (row.Subject, row.State).Should().Be(("Valheim", KnowledgeFileStates.Read));
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();

        var document = (await client.GetFromJsonAsync(
            HarnessRoutes.KnowledgeDocumentOf(KnowledgeSourceKinds.FolderId) + "?path=" + row.Path, AgentContractsJsonContext.Default.KnowledgeDocument))!;
        document.Markdown.Should().Be(
            "# Valheim troubleshooting\n\n## Valheim: friends cannot join\n\nOpen the game port.\n\n## Valheim: server lags\n\nLower the world size.\n");
        document.Attribution!.Credit.Should().Be(Attribution);
        document.Attribution.Licence.Should().Be("CC BY-NC-SA 3.0");
        document.Editable.Should().BeTrue();

        await fx.RunKnowledgeAsync();
        var message = await MessageAsync(fx, "My friends cannot join my Valheim server");
        message.Should().Contain("Reference notes").And.Contain("Open the game port.").And.Contain("(" + Attribution + ")");
        message.Should().NotContain("Saved entries");
    }

    [Fact]
    public async Task Confirming_into_a_folder_that_is_not_there_is_refused_and_the_drafts_stay()
    {
        await using var fx = new HarnessFixture();
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
        var writeUp = (await DraftsAsync(fx)).WriteUps.Single();

        using var client = fx.OperatorClient();
        var refused = await client.PostAsJsonAsync(
            HarnessRoutes.KnowledgeWriteUpConfirm(writeUp.Id), new KnowledgeConfirm { Folder = "nowhere" }, AgentContractsJsonContext.Default.KnowledgeConfirm);

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await DraftsAsync(fx)).WriteUps.Should().ContainSingle();
    }

    [Fact]
    public async Task Confirming_drops_the_drafts_taken_out_and_discarding_drops_them_all()
    {
        await using var fx = new HarnessFixture();
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));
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

        using var client = fx.OperatorClient();
        (await client.PostAsJsonAsync(HarnessRoutes.KnowledgeWriteUpConfirm(first.Id), new KnowledgeConfirm(), AgentContractsJsonContext.Default.KnowledgeConfirm))
            .EnsureSuccessStatusCode();
        var document = (await client.GetFromJsonAsync(
            HarnessRoutes.KnowledgeDocumentOf("folder") + "?path=valheim-troubleshooting.md", AgentContractsJsonContext.Default.KnowledgeDocument))!;
        document.Markdown.Should().Contain("friends cannot join").And.NotContain("server lags").And.NotContain("Edited.");
        (await client.DeleteAsync(HarnessRoutes.KnowledgeWriteUpPath(second.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
        (await client.PostAsJsonAsync(HarnessRoutes.KnowledgeWriteUpConfirm("wu-nothing"), new KnowledgeConfirm(), AgentContractsJsonContext.Default.KnowledgeConfirm))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_write_up_of_two_kinds_is_written_as_a_document_for_each_so_every_label_stays_exact()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Writer());
        var book = new KnowledgeBook(
            fx.Services.GetRequiredService<IMemoryStore>(), "kgsm", () => fx.Clock.GetUtcNow(), fx.Services.GetRequiredService<AgentKnowledge>());
        var written = await book.WriteDraftsAsync(
            new DraftSource("Valheim guide", "Valheim", null, null, Attribution, null),
            [new DraftSection("Valheim: friends cannot join", "Forward the ports.", null)], null, CancellationToken.None);
        written.Refusal.Should().BeNull();
        var id = written.Value!.Id;
        var other = await PutAsync(fx, written.Value.Sections.Single().Key, new KnowledgeWrite
        {
            Heading = "Valheim: friends cannot join", Text = "Forward the ports.", Kind = "trouble",
        });
        other.EnsureSuccessStatusCode();
        await book.WriteDraftsAsync(
            new DraftSource("Valheim guide", "Valheim", null, null, Attribution, null),
            [new DraftSection("Valheim: world name", "A launch argument.", null)], null, CancellationToken.None);

        var confirmed = await book.ConfirmAsync(id, "", CancellationToken.None);

        confirmed.Refusal.Should().BeNull();
        var entries = await EntriesAsync(fx);
        entries.Documents.Select(d => (d.Name, d.Kind)).Should().Equal(("valheim-guide-trouble.md", "trouble"), ("valheim-guide.md", null));
    }

    [Fact]
    public async Task A_draft_or_a_confirm_for_no_such_write_up_is_refused_and_a_draft_is_checked_as_a_section_is()
    {
        await using var fx = new HarnessFixture();
        var long300 = string.Join(' ', Enumerable.Repeat("word", 301));
        await TurnAsync(fx, Writer(), true, Steps.LoadSkill("write-up"), Steps.Call(TwoSections), Steps.Say("Done."));

        var none = await PutAsync(fx, "kn-nothing", new KnowledgeWrite { Heading = "A", Text = "Text." });
        var noHeading = await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite { Heading = " ", Text = "Text." });
        var tooLong = await PutAsync(fx, "kn-valheim-server-lags", new KnowledgeWrite { Heading = "Long", Text = long300 });
        var badKey = await PutAsync(fx, "Valheim_join", new KnowledgeWrite { Heading = "Join", Text = "Text." });

        none.StatusCode.Should().Be(HttpStatusCode.NotFound);
        noHeading.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await tooLong.Content.ReadAsStringAsync()).Should().Contain("301 words and the most is 300");
        badKey.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_section_over_the_cap_or_with_no_heading_writes_nothing()
    {
        await using var fx = new HarnessFixture();
        var tooLong = string.Join(' ', Enumerable.Repeat("word", 301));

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("Valheim: long", tooLong)),
            Steps.Call(Section("", "No heading.")),
            Steps.Say("Done."));

        var failures = frames.Where(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")!).ToList();
        failures.Should().HaveCount(2);
        failures[0].Should().Contain("301 words and the most is 300");
        failures[1].Should().Contain("needs a heading");
        (await DraftsAsync(fx)).WriteUps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_heading_the_folder_or_the_write_up_already_hold_is_refused_and_differs_from_lets_a_draft_say_where_it_disagrees()
    {
        await using var fx = new HarnessFixture();
        await SeedNoteAsync(fx, "Valheim", "Valheim: friends cannot join", "Open the port.");

        var frames = await TurnAsync(
            fx, Writer(), true, Steps.LoadSkill("write-up"),
            Steps.Call(Section("valheim: Friends cannot join", "Forward two ports.")),
            Steps.Call(Section("Valheim: server lags", "Lower the world size.")),
            Steps.Call(Section("Valheim: server lags", "Lower it again.")),
            Steps.Call(Section("Valheim: friends cannot join", "Forward two ports.", "valheim/valheim-valheim-friends-cannot-join.md")),
            Steps.Say("Done."));

        var failures = frames.Where(f => f.Type == "tool.failed" && f.Str("tool") == WriteKnowledgeTool.Name).Select(f => f.Str("text")!).ToList();
        failures[0].Should().Contain("The notes already hold \"valheim: Friends cannot join\" in ");
        failures[1].Should().Contain("This write-up already holds \"Valheim: server lags\" (kn-valheim-server-lags)");
        failures.Should().HaveCount(2);
        var sections = (await DraftsAsync(fx)).WriteUps.Single().Sections;
        sections.Select(s => s.Text).Should().BeEquivalentTo("Lower the world size.", "Forward two ports.");
        sections.Single(s => s.Differs is not null).Differs.Should().Be("valheim/valheim-valheim-friends-cannot-join.md");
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

    // ---- beside a message ---------------------------------------------------------------------

    [Fact]
    public async Task A_passage_stands_beside_a_message_whole_with_its_credit_marked_in_memory_used_and_after_the_persons_own_matches()
    {
        await using var fx = Meaning("join");
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "valheim-server"), new MemoryWrite { Summary = "Valheim server: Una's world is Midgard", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SeedNoteAsync(fx, "Valheim", "Friends cannot join", "Open the game port.");

        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var stream = await fx.OpenTurnAsync(hash, prompt: "Friends cannot join my Valheim server");
        var frames = await stream.ReadToEndAsync();

        var used = frames.Single(f => f.Type == "memory.used").Data.GetProperty("entries").EnumerateArray().ToList();
        used.Should().HaveCount(2);
        used[0].GetProperty("key").GetString().Should().Be("valheim-server");
        used[1].GetProperty("knowledge").GetBoolean().Should().BeTrue();
        var message = fx.Scheduler.Requests.Last().Messages[^1].Content;
        message.Should().Contain("Open the game port.").And.Contain("(" + Attribution + ")").And.Contain("/knowledge/folder/valheim/");
        message.IndexOf("Saved entries", StringComparison.Ordinal).Should().BeLessThan(message.IndexOf("Reference notes", StringComparison.Ordinal));

        using var history = fx.Client();
        var read = await history.GetFromJsonAsync(
            HarnessRoutes.Conversation("user-1", "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        read!.Entries.Single(e => e.Turn is not null).Turn!.Memories.Should().Contain(m => m.Knowledge == true && m.Key == used[1].GetProperty("key").GetString());
    }

    [Fact]
    public async Task The_limit_of_knowledge_passages_is_its_own()
    {
        await using var fx = Meaning("join");
        for (var i = 1; i <= 4; i++)
            await SeedNoteAsync(fx, "Valheim", $"Joining the server fails {i}", $"Joining step {i}.");

        var message = await MessageAsync(fx, "Joining my Valheim server fails");

        message.Split("\n- Valheim > Joining the server fails").Length.Should().Be(3, "two passages beside a message");
    }

    [Fact]
    public async Task A_note_stands_beside_a_message_by_its_meaning_and_never_by_a_word_they_share()
    {
        await using var fx = Meaning("whitelist", "locked out");
        await SeedNoteAsync(
            fx, "Minecraft", "The whitelist has no effect", "Names in the list do nothing while the servers file turns it off. Restart the server.");
        await SeedNoteAsync(fx, "Valheim", "Everyone is locked out", "The permitted list has an entry.");

        (await MessageAsync(fx, "list my servers")).Should().NotContain("Reference notes");
        (await MessageAsync(fx, "restart the Minecraft server")).Should().NotContain("Reference notes");
        (await MessageAsync(fx, "we are all locked out")).Should().Contain("Everyone is locked out").And.NotContain("whitelist");
    }

    [Fact]
    public async Task A_host_with_no_embedding_model_puts_no_passage_beside_a_message()
    {
        await using var fx = new HarnessFixture();
        await SeedNoteAsync(fx, "Valheim", "Friends cannot join", "Open the game port.");

        (await MessageAsync(fx, "Friends cannot join my Valheim server")).Should().NotContain("Reference notes");
    }

    [Fact]
    public async Task A_message_naming_a_subject_gets_that_subjects_passages_and_those_of_none_though_another_scores_as_high()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(new SameMeaningEmbedder());
        });
        await SeedNoteAsync(fx, "Factorio", "Friends cannot join", "Forward port 34197.");
        await SeedNoteAsync(fx, "Minecraft", "Friends cannot join", "Forward port 25565.");
        await SeedAsync(fx, "", "Servers", "# Servers\n\n## Friends cannot join\n\nCheck the firewall.\n");

        var named = await MessageAsync(fx, "Friends can't join my Factorio server");

        named.Should().Contain("Forward port 34197.").And.Contain("Check the firewall.").And.NotContain("25565");
    }

    [Fact]
    public async Task A_passage_beside_an_earlier_message_of_the_conversation_is_not_written_again_until_it_changes()
    {
        await using var fx = Meaning("join", "list");
        await SeedNoteAsync(fx, "Valheim", "Friends cannot join", "Open the game port.");
        await SeedNoteAsync(fx, "Valheim", "Friends cannot see the server in the list", "Set it public.");

        var first = await MessageAsync(fx, "Friends cannot join my Valheim server", "c-same");
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await MessageAsync(fx, "My friends still cannot join", "c-same");
        var elsewhere = await MessageAsync(fx, "My friends still cannot join", "c-other");

        first.Should().Contain("Open the game port.");
        second.Should().NotContain("Open the game port.", "the passage stands beside the first message");
        elsewhere.Should().Contain("Open the game port.");
    }

    [Fact]
    public async Task A_picture_stands_beside_a_message_as_a_line_found_by_what_its_description_says()
    {
        await using var fx = Meaning("boarding");
        var folder = await fx.Services.GetRequiredService<AgentKnowledge>().FolderAsync("kgsm");
        folder.CreateFile("boarding.png", [137, 80, 78, 71]).Outcome.Should().Be(FolderOutcome.Done);
        await fx.RunKnowledgeAsync();
        using var client = fx.OperatorClient();
        (await client.PutAsJsonAsync(
            HarnessRoutes.KnowledgeSourceDescription("folder"), new KnowledgeDescription { Path = "boarding.png", Text = "A boarding pass for the flight to Madrid." },
            AgentContractsJsonContext.Default.KnowledgeDescription)).EnsureSuccessStatusCode();
        await fx.RunKnowledgeAsync();

        var message = await MessageAsync(fx, "Where is my boarding pass?");

        message.Should().Contain(AgentKnowledge.MountPath + "/folder/boarding.png, picture").And.Contain("A boarding pass for the flight to Madrid.");
    }

    // ---- what the model reads ---------------------------------------------------------------

    [Fact]
    public async Task A_subjects_notes_are_read_whole_those_of_the_kind_asked_then_those_of_none_and_a_subject_with_none_says_which_there_are()
    {
        await using var fx = new HarnessFixture();
        await SeedNoteAsync(fx, "Valheim", "A player is refused for a mod mismatch", "Match the mod versions.");
        await SeedNoteAsync(fx, "Valheim", "How it runs on this machine", "Ports 2456 to 2458, UDP.", kind: "trouble");
        await SeedNoteAsync(fx, "Valheim", "World", "The world's name is a launch argument.", kind: "settings");
        await SeedNoteAsync(fx, "Factorio", "Friends cannot join", "Forward 34197.", kind: "trouble");
        var reader = new KnowledgeReader(
            fx.Services.GetRequiredService<EmbeddingEngine>(), fx.Services.GetRequiredService<AgentKnowledge>(), "kgsm");

        var all = await reader.NotesAsync("valheim", null, CancellationToken.None);
        var trouble = await reader.NotesAsync("Valheim: Dedicated", "Trouble", CancellationToken.None);
        var settings = await reader.NotesAsync("Valheim", "settings", CancellationToken.None);
        var unknown = await reader.NotesAsync("Factorio", "settings", CancellationToken.None);
        var none = await reader.NotesAsync("Core Keeper", null, CancellationToken.None);

        all.Shown.Should().Be(3);
        all.Text.Should().NotContain("34197");
        trouble.Shown.Should().Be(2);
        trouble.Text.Should().StartWith("## ").And.Contain("Ports 2456 to 2458, UDP.\n(" + Attribution + ")").And.Contain("Match the mod versions.")
            .And.NotContain("launch argument");
        trouble.Text.IndexOf("Ports 2456", StringComparison.Ordinal).Should().BeLessThan(trouble.Text.IndexOf("mod versions", StringComparison.Ordinal),
            "the kind's own passage comes before the one nobody has sorted");
        (settings.Shown, settings.Text.Contains("launch argument", StringComparison.Ordinal), settings.Text.Contains("Ports 2456", StringComparison.Ordinal)).Should().Be((2, true, false));
        unknown.Should().Be(new KnowledgeNotes("The notes on Factorio hold nothing of the kind \"settings\". Their kinds are: trouble.", 0));
        none.Should().Be(new KnowledgeNotes("There are no reference notes on \"Core Keeper\". The notes cover: Factorio, Valheim.", 0));
    }

    [Fact]
    public async Task Recall_lists_the_knowledge_after_the_persons_entries_by_its_words_and_the_model_reads_a_document_whole_with_read_and_finds_lines_with_grep()
    {
        await using var fx = new HarnessFixture();
        using (var client = fx.Client())
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "valheim-server"), new MemoryWrite { Summary = "Valheim world is Midgard", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SeedNoteAsync(fx, "Valheim", "Friends cannot join", "Open the game port.\nThen restart.");
        var path = AgentKnowledge.MountPath + "/folder/valheim/valheim-friends-cannot-join.md";

        var frames = await TurnAsync(
            fx, Profiles.Kgsm(), false,
            Steps.Call(("recall", """{"query":"valheim"}""")),
            Steps.Call(("read", $$"""{"path":"{{path}}"}""")),
            Steps.Call(("grep", $$"""{"pattern":"restart","path":"{{AgentKnowledge.MountPath}}"}""")),
            Steps.Call(("read", $$"""{"path":"{{AgentKnowledge.MountPath}}/folder/../../etc"}""")),
            Steps.Say("Done."));

        var results = frames.Where(f => f.Type is "tool.success" or "tool.failed").Select(f => f.Str("text")!).ToList();
        results[0].Should().Contain("- key valheim-server: Valheim world is Midgard").And.Contain("Reference notes of this assistant's knowledge match");
        results[0].IndexOf("valheim-server", StringComparison.Ordinal).Should().BeLessThan(results[0].IndexOf("Reference notes", StringComparison.Ordinal));
        results[0].Should().Contain(path);
        results[1].Should().Contain("## Friends cannot join").And.Contain("Open the game port.").And.Contain("Then restart.");
        results[2].Should().Contain("valheim-friends-cannot-join.md:").And.Contain("Then restart.");
        frames.Should().Contain(f => f.Type == "tool.failed" && f.Str("text")!.Contains("is outside every mount"));
    }

    [Fact]
    public async Task Recall_shows_the_whole_passage_that_matched_and_the_words_around_the_match_of_one_the_result_has_no_room_for()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ILlmContextWindow>();
            builder.Services.AddSingleton<ILlmContextWindow>(new FixedWindow(20_000));
        });
        // The end of each note is far from the word that finds it, and all of them together are more than a result may hold.
        for (var i = 1; i <= 6; i++)
            await SeedNoteAsync(fx, "Valheim", $"Crossplay {i}", $"Crossplay is a launch flag.\n\n{string.Join(' ', Enumerable.Repeat($"filler{i}", 170))}\n\nEnd {i}: open 2459.");

        var frames = await TurnAsync(fx, Profiles.Kgsm(), false, Steps.Call(("recall", """{"query":"crossplay"}""")), Steps.Say("Done."));

        var result = frames.Single(f => f.Type == "tool.success").Str("text")!;
        var whole = Enumerable.Range(1, 6).Count(i => result.Contains($"End {i}: open 2459.", StringComparison.Ordinal));
        whole.Should().BeInRange(1, 5, "the room of a result is a share of the window");
        Enumerable.Range(1, 6).Should().OnlyContain(i => result.Contains($"Crossplay {i} (", StringComparison.Ordinal), "each match is named, whole or not");
    }

    // ---- subjects ------------------------------------------------------------------------------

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
        KnowledgeSubjects.Named("Is the Terrária server down?", subjects).Should().Equal("Terraria");
        KnowledgeSubjects.Named("anything", []).Should().BeEmpty();
    }
}
