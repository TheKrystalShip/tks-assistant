using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The cut of an agent's knowledge its definition sets: its check, how the registry holds it, the request it makes of the
/// engine and the reminder the engine's answer becomes; and a directory added under a name.
/// </summary>
public sealed class KnowledgeCutTests : IDisposable
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    // The vector id the topic embedder's model file gives, at the width the engine stores.
    private const string Model = "embeddinggemma-2/embeddinggemma-2-topics";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "knowledge-cut-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relative, string text)
    {
        var full = Path.Combine(_directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private static ProfileKnowledge Cut(double floor = 0.5, string collection = "rules", string model = Model, int width = 256) => new()
    {
        Documents = 3,
        Whole = true,
        Links = true,
        Budget = 12_000,
        Floors = [new ProfileKnowledgeFloor { Collection = collection, Floor = floor, Model = model, Width = width }],
    };

    private static HarnessFixture Meaning(Logs? logs = null, int? knowledgeLimit = null, params string[] topics) => new(configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(new TopicEmbedder(topics));
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        if (knowledgeLimit is { } limit)
            builder.Configuration["Harness:KnowledgeMatchLimit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
    });

    // Places a text by the topics it names: texts that share a topic are near each other, and one that names none is near nothing.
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

    internal sealed class Logs : ILoggerProvider
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(Logs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines)
                    owner.Lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private async Task AddRulesAsync(HarnessFixture fx, string name = "rules")
    {
        using var operators = fx.OperatorClient();
        (await operators.PostAsJsonAsync(
            "/knowledge/directories", new KnowledgeDirectoryAdd { Path = _directory, Name = name }, Json.KnowledgeDirectoryAdd)).EnsureSuccessStatusCode();
        await fx.RunKnowledgeAsync();
    }

    private static async Task<(string Message, List<Frame> Frames)> MessageAsync(HarnessFixture fx, string prompt, string? conversation = null)
    {
        var hash = fx.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!.Hash;
        fx.Scheduler.Enqueue(Steps.Say("Done."));
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: conversation ?? "c-" + id);
        var frames = await stream.ReadToEndAsync();
        return (fx.Scheduler.Requests.Last().Messages[^1].Content, frames);
    }

    // ---- the check ----------------------------------------------------------------------------

    [Fact]
    public void Each_fault_of_the_knowledge_settings_is_found_naming_its_field()
    {
        ProfileKnowledge.Problems(null).Should().BeEmpty();
        ProfileKnowledge.Problems(Cut()).Should().BeEmpty();

        ProfileKnowledge.Problems(new ProfileKnowledge()).Should().Equal("knowledge.documents is required");
        ProfileKnowledge.Problems(new ProfileKnowledge { Documents = 0 }).Single().Should().StartWith("knowledge.documents is 0");
        ProfileKnowledge.Problems(new ProfileKnowledge { Documents = 21 }).Single().Should().StartWith("knowledge.documents is 21");
        ProfileKnowledge.Problems(new ProfileKnowledge { Documents = 7, Budget = 999 }).Single().Should().StartWith("knowledge.budget is 999");
        ProfileKnowledge.Problems(new ProfileKnowledge { Documents = 7, Budget = 100_001 }).Single().Should().StartWith("knowledge.budget is 100001");
        ProfileKnowledge.Problems(Cut(floor: 1)).Single().Should().StartWith("knowledge.floors[0].floor is 1;");
        ProfileKnowledge.Problems(Cut(floor: 0)).Single().Should().StartWith("knowledge.floors[0].floor is 0;");
        ProfileKnowledge.Problems(Cut(collection: " ")).Should().Equal("knowledge.floors[0].collection is required");
        ProfileKnowledge.Problems(Cut(model: "")).Should().Equal("knowledge.floors[0].model is required");
        ProfileKnowledge.Problems(Cut(width: 0)).Single().Should().StartWith("knowledge.floors[0].width is 0;");
        ProfileKnowledge.Problems(new ProfileKnowledge
        {
            Documents = 7,
            Floors =
            [
                new ProfileKnowledgeFloor { Collection = "srd", Floor = 0.7, Model = Model, Width = 256 },
                new ProfileKnowledgeFloor { Collection = "srd", Floor = 0.8, Model = Model, Width = 256 },
                new ProfileKnowledgeFloor { Collection = "notes", Model = Model },
            ],
        }).Should().Equal(
            "knowledge.floors[1].collection 'srd' has a floor already", "knowledge.floors[2].floor is required", "knowledge.floors[2].width is required");
    }

    // ---- the registry -------------------------------------------------------------------------

    [Fact]
    public async Task A_cut_with_a_fault_is_left_out_whole_with_a_warning_and_the_profile_stands()
    {
        var logs = new Logs();
        await using var fx = Meaning(logs);

        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = Cut(floor: 1.5) });

        hash.Should().NotBeNullOrEmpty();
        fx.Services.GetRequiredService<ProfileRegistry>().Knowledge("kgsm").Should().BeNull();
        logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("kgsm") && l.Text.Contains("knowledge.floors[0].floor is 1.5"));
    }

    [Fact]
    public void Memory_and_knowledge_move_the_hash_as_what_the_prefix_holds_does()
    {
        var plain = Profiles.Kgsm().ContentHash();

        (Profiles.Kgsm() with { Knowledge = Cut() }).ContentHash().Should().Be(plain, "the cut changes nothing before the conversation");
        (Profiles.Kgsm() with { Memory = false }).ContentHash().Should().NotBe(plain, "the memory switch changes the tools and the prompt");
    }

    [Fact]
    public async Task Memory_said_true_registers_as_left_out()
    {
        await using var fx = new HarnessFixture();

        var plain = await fx.RegisterAsync(Profiles.Kgsm());
        var said = await fx.RegisterAsync(Profiles.Kgsm() with { Memory = true });
        var off = await fx.RegisterAsync(Profiles.Kgsm() with { Memory = false });

        said.Should().Be(plain);
        off.Should().NotBe(plain);
    }

    [Fact]
    public async Task A_definition_read_again_with_another_cut_keeps_the_family_and_the_next_turn_takes_the_new_cut()
    {
        await using var fx = Meaning(topics: ["grapple"]);
        Write("grappling.md", "# Grappling\n\nA grapple ends when the creature escapes. See [Conditions](conditions.md).\n");
        Write("conditions.md", "# Conditions\n\n## Restrained\n\nSpeed is 0.\n");
        await AddRulesAsync(fx);

        var first = await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = Cut() with { Links = false } });
        var (before, _) = await MessageAsync(fx, "How does a grapple end?");
        var second = await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = Cut() });
        var (after, _) = await MessageAsync(fx, "How does a grapple end?");

        second.Should().Be(first);
        before.Should().Contain("A grapple ends when the creature escapes.").And.NotContain("Speed is 0.");
        after.Should().Contain("Speed is 0.", "the next turn follows the links the new cut asks for");
    }

    [Fact]
    public async Task A_floor_on_another_model_or_overriding_the_operators_is_logged_once_for_a_set_read_again_unchanged()
    {
        var logs = new Logs();
        await using var fx = Meaning(logs);
        var knowledge = new ProfileKnowledge
        {
            Documents = 7,
            Floors =
            [
                new ProfileKnowledgeFloor { Collection = "srd-5.1", Floor = 0.73, Model = Model, Width = 256 },
                new ProfileKnowledgeFloor { Collection = "notes", Floor = 0.8, Model = "embeddinggemma-2/q8_0", Width = 256 },
            ],
        };

        await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = knowledge });
        await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = knowledge });

        var notes = logs.Lines.Where(l => l.Level == LogLevel.Information && l.Text.StartsWith("The knowledge of kgsm:", StringComparison.Ordinal))
            .Select(l => l.Text).ToList();
        notes.Should().Equal(
            "The knowledge of kgsm: the floor 0.73 of 'srd-5.1' stands in place of the operator's floor 0.7",
            "The knowledge of kgsm: the floor 0.8 of 'notes' is measured on embeddinggemma-2/q8_0 at 256 and this host runs "
            + Model + " at 256, so the floor 0.7 applies instead");
    }

    // ---- the request and the reminder ---------------------------------------------------------

    [Fact]
    public void The_request_carries_the_cut_and_holds_the_file_lines_to_the_limit()
    {
        var request = MemoryMatches.KnowledgeRequest("dnd", "How does a grapple end?", 2, null, Cut());

        request.Limit.Should().Be(2);
        request.FileLimit.Should().Be(2);
        request.Cut.Should().BeEquivalentTo(new KnowledgeCut(3, true, true, 12_000, [new KnowledgeFloor("rules", Model, 256, 0.5)]));
        MemoryMatches.KnowledgeRequest("dnd", "How does a grapple end?", 2, null).Cut.Should().BeNull();
    }

    [Fact]
    public async Task A_whole_document_and_the_first_passage_of_one_it_links_to_stand_beside_the_message_the_linked_one_marked_link()
    {
        await using var fx = Meaning(topics: ["grapple"]);
        Write("grappling.md", "# Grappling\n\nA grapple ends when the creature escapes. See [Conditions](conditions.md).\n");
        Write("conditions.md", "# Conditions\n\n## Restrained\n\nSpeed is 0.\n\n## Prone\n\nCrawl only.\n");
        await AddRulesAsync(fx);
        await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = Cut() });

        var (message, frames) = await MessageAsync(fx, "How does a grapple end?");

        message.Should().Contain("- Grappling (/knowledge/rules/grappling.md)\n<quoted source=\"/knowledge/rules/grappling.md\">\n# Grappling\n\nA grapple ends when the creature escapes. See Conditions.\n</quoted>\n- Conditions")
            .And.EndWith("- Conditions > Restrained (/knowledge/rules/conditions.md)\n<quoted source=\"/knowledge/rules/conditions.md\">\n## Restrained\n\nSpeed is 0.\n</quoted>\n</system-reminder>");
        var used = frames.Single(f => f.Type == "memory.used").Data.GetProperty("entries").EnumerateArray()
            .Select(e => (Key: e.GetProperty("key").GetString()!, Match: e.GetProperty("match").GetString()!)).ToList();
        used.Should().HaveCount(2);
        used[0].Key.Should().StartWith("document:");
        used[0].Match.Should().Be(MemoryMatchKinds.Meaning);
        used[1].Match.Should().Be(MemoryMatchKinds.Link);
    }

    [Fact]
    public async Task A_knowledge_limit_of_zero_places_nothing_under_any_cut()
    {
        await using var fx = Meaning(knowledgeLimit: 0, topics: ["grapple"]);
        Write("grappling.md", "# Grappling\n\nA grapple ends when the creature escapes.\n");
        await AddRulesAsync(fx);
        await fx.RegisterAsync(Profiles.Kgsm() with { Knowledge = Cut() });

        var (message, _) = await MessageAsync(fx, "How does a grapple end?");

        message.Should().NotContain("Reference notes").And.NotContain("A grapple ends");
    }

    // ---- a directory under a name -------------------------------------------------------------

    [Fact]
    public async Task A_directory_added_under_a_name_is_read_at_that_name_and_a_name_that_breaks_the_rule_or_is_taken_is_refused()
    {
        await using var fx = new HarnessFixture();
        Write("rules/spells/fireball.md", "# Fireball\n\nA bright streak.\n");
        Write("other/a.md", "# A\n");
        Write("third/b.md", "# B\n");
        using var operators = fx.OperatorClient();
        Task<HttpResponseMessage> AddAsync(string path, string? name) => operators.PostAsJsonAsync(
            "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, path), Name = name }, Json.KnowledgeDirectoryAdd);

        var named = await AddAsync("rules", "srd-5.1");
        var taken = await AddAsync("other", "srd-5.1");
        var unnamed = await AddAsync("third", null);

        named.StatusCode.Should().Be(HttpStatusCode.OK);
        (await named.Content.ReadFromJsonAsync(Json.KnowledgeSource))!.Id.Should().Be("srd-5.1");
        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await taken.Content.ReadFromJsonAsync(Json.HarnessError))!.Error.Should().Be(HarnessErrors.Conflict);
        (await unnamed.Content.ReadFromJsonAsync(Json.KnowledgeSource))!.Id.Should().MatchRegex("^dir-[0-9a-f]{8}$");
        var knowledge = fx.Services.GetRequiredService<AgentKnowledge>();
        knowledge.Source("kgsm", "srd-5.1")!.Spec.Root.Should().Be(Path.Combine(_directory, "rules"), "the taken name's collection is untouched");
        knowledge.DisplayPath("kgsm", "srd-5.1", Path.Combine(_directory, "rules", "spells", "fireball.md"))
            .Should().Be("/knowledge/srd-5.1/spells/fireball.md");

        foreach (var bad in new[] { "Upper", "-lead", ".lead", "folder", "dir-abc", "a b", new string('a', 49) })
        {
            var refused = await AddAsync("other", bad);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
            (await refused.Content.ReadFromJsonAsync(Json.HarnessError))!.Error.Should().Be(HarnessErrors.BadRequest, bad);
        }

        (await AddAsync("other", new string('a', 48))).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
