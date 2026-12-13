using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The rules the memory's searches keep that the reader sees only in what stands beside a message or what <c>recall</c>
/// lists: how many candidates each search reads, how an excerpt is cut, how the two searches' lists merge, how each
/// entry is marked, a vector that no longer matches its entry, and the floors <c>recall</c> keeps.
/// </summary>
public class MemorySearchRulesTests
{
    private const string Una = "user-1";

    /// <summary>
    /// An embedder that places a text by the topics it names, a topic being any of its words: one dimension per topic,
    /// and one more for a text that names none, so such a text is near nothing that names a topic.
    /// </summary>
    private sealed class TopicEmbedder(params string[][] topics) : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-topics";

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(Vector)]);

        private float[] Vector(string text)
        {
            var vector = new float[topics.Length + 1];
            for (var i = 0; i < topics.Length; i++)
                vector[i] = topics[i].Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 1f : 0f;
            if (vector.All(v => v == 0f))
                vector[^1] = 1f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }
    }

    private static readonly string[] Online = ["online", "wifi", "router"];

    private static readonly string[] Garage = ["garage", "bicycle"];

    private static HarnessFixture With(TopicEmbedder embedder, Dictionary<string, string?>? settings = null) => new(settings, configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(embedder);
    });

    private static async Task PutAsync(HarnessFixture fx, string key, string summary, string body)
    {
        using var client = fx.Client(HarnessFixture.KgsmKey);
        var put = await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = summary, Body = body, Always = false },
            AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
    }

    private static Task SeedNoteAsync(HarnessFixture fx, string key, string heading, string text) =>
        fx.Services.GetRequiredService<IMemoryStore>().WriteAsync(
            MemoryOwners.Knowledge,
            new MemoryRecord(key, heading, text, fx.Clock.GetUtcNow(), null, "kgsm", Always: false)
            {
                Knowledge = new KnowledgeInfo(
                    false, null, "Club", new KnowledgeSource("Club", "https://example.org/club", "CC BY 4.0", null),
                    null, null, false, null, fx.Clock.GetUtcNow(), KnowledgeWriters.Person, null)
            });

    private static async Task EmbedAsync(HarnessFixture fx)
    {
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        (await harness.EmbedMemoriesAsync("kgsm", Una, 64, CancellationToken.None)).Value!.Waiting.Should().Be(0);
        (await harness.EmbedKnowledgeAsync("kgsm", 64, CancellationToken.None)).Value!.Waiting.Should().Be(0);
    }

    private static async Task<List<Frame>> TurnAsync(HarnessFixture fx, string prompt, params ModelStep[] steps)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(steps);
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: "c-" + id);
        return await stream.ReadToEndAsync();
    }

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt)
    {
        await TurnAsync(fx, prompt);
        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    [Fact]
    public async Task Each_search_reads_twelve_entries_however_high_the_limit()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryMatchLimit"] = "20" });
        for (var i = 1; i <= 15; i++)
            await PutAsync(fx, $"ticket-{i}", $"Concert ticket {i}", $"Row F, seat {i}.");

        var message = await MessageAsync(fx, "Which concert ticket is mine?");

        message.Split("- key ticket-").Length.Should().Be(13);
    }

    [Fact]
    public async Task An_excerpt_is_cut_at_two_hundred_and_forty_characters()
    {
        await using var fx = With(new TopicEmbedder(Online));
        var body = "WiFi CasaMar_5G, password gaviota.\n" + string.Join(' ', Enumerable.Range(1, 60).Select(i => $"note{i}"));
        await PutAsync(fx, "flat", "Holiday flat", body);
        await EmbedAsync(fx);

        var message = await MessageAsync(fx, "How do I get online?");

        var flat = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        message.Should().Contain("- key flat: Holiday flat (saved ").And.Contain("\n  " + flat[..240] + "…\n");
    }

    [Fact]
    public async Task An_entry_only_words_find_comes_before_one_only_meaning_finds_at_the_same_place()
    {
        await using var fx = With(new TopicEmbedder(Online));
        await PutAsync(fx, "flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota.");
        await PutAsync(fx, "pump", "Bicycle pump", "In the shed, behind the skis.");
        await EmbedAsync(fx);

        var message = await MessageAsync(fx, "Where is the bicycle pump? And how do I get online?");

        var pump = message.IndexOf("- key pump:", StringComparison.Ordinal);
        var flat = message.IndexOf("- key flat:", StringComparison.Ordinal);
        pump.Should().BePositive();
        flat.Should().BeGreaterThan(pump, "both stand first in their own list, and the words' list is merged first");
    }

    [Fact]
    public async Task Each_entry_beside_a_message_is_marked_by_the_searches_that_found_it_and_one_both_find_leads()
    {
        await using var fx = With(new TopicEmbedder(Online));
        await PutAsync(fx, "flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota.");
        await PutAsync(fx, "pump", "Bicycle pump", "In the shed, behind the skis.");
        await PutAsync(fx, "router", "Getting online at the club", "The router is in the office.");
        await EmbedAsync(fx);

        var frames = await TurnAsync(fx, "Where is the bicycle pump? And how do I get online?");

        var used = frames.Single(f => f.Event == FrameTypes.MemoryUsed);
        var entries = JsonSerializer.Deserialize(used.Data.GetRawText(), AgentContractsJsonContext.Default.MemoryUsedFrame)!.Entries;
        entries[0].Key.Should().Be("router");
        entries.ToDictionary(e => e.Key, e => e.Match).Should().Equal(new Dictionary<string, string>
        {
            ["router"] = MemoryMatchKinds.Both,
            ["pump"] = MemoryMatchKinds.Words,
            ["flat"] = MemoryMatchKinds.Meaning,
        });
    }

    [Fact]
    public async Task A_vector_of_what_an_entry_said_before_finds_nothing()
    {
        await using var fx = With(new TopicEmbedder(Online));
        await PutAsync(fx, "flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota.");
        await EmbedAsync(fx);

        var before = await MessageAsync(fx, "How do I get online?");
        await PutAsync(fx, "flat", "Holiday flat", "Bring towels and sunscreen.");
        var after = await MessageAsync(fx, "How do I get online?");

        before.Should().Contain("- key flat: Holiday flat");
        after.Should().NotContain("Saved entries", "the entry's vector is of its old text, which named the topic");
    }

    [Fact]
    public async Task Recall_finds_by_meaning_and_holds_the_notes_to_the_knowledge_floor()
    {
        await using var fx = With(
            new TopicEmbedder(Online, Garage),
            new Dictionary<string, string?> { ["Harness:MemoryMatchFloor"] = "0.7", ["Harness:KnowledgeMatchFloor"] = "0.8" });
        await PutAsync(fx, "flat", "Holiday flat", "WiFi in the hall, bikes in the garage.");
        await SeedNoteAsync(fx, "kn-full", "Club router", "The router is in the office.");
        await SeedNoteAsync(fx, "kn-half", "Club racks", "WiFi and bicycle racks by the door.");
        await EmbedAsync(fx);

        var frames = await TurnAsync(fx, "Hi.", Steps.Call(("recall", """{"query":"online"}""")), Steps.Say("Noted."));

        var result = frames.Single(f => f.Type == "tool.success").Str("text")!;
        result.Should().Contain("- key flat: Holiday flat", "its cosine, about 0.71, is over the memory's floor");
        result.Should().Contain("- key kn-full: Club router (reference note)");
        result.Should().NotContain("kn-half", "its cosine, about 0.71, is under the knowledge's own floor");
    }
}
