using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The memory found by meaning: entries embedded in the background, and a message's nearest entries beside it.</summary>
public class MemoryMeaningTests
{
    private const string Una = "user-1";

    /// <summary>
    /// An embedder that places a text by the topics its words name, in English or Spanish, with a dimension every text
    /// shares: texts of one topic score 1, a text of none against one of a topic about 0.29.
    /// </summary>
    private sealed class TopicEmbedder : ITextEmbedder
    {
        private static readonly string[][] Topics =
        [
            ["online", "internet", "wifi", "router"],
            ["windscreen", "glass", "insurance", "cover"],
            ["locker", "taquilla", "candado", "combination", "combinacion", "gym", "gimnasio"],
        ];

        public string? Model => "embeddinggemma-2-topics";

        public int Calls { get; private set; }

        public bool Ready { get; set; } = true;

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            if (!Ready)
                return Task.FromResult<IReadOnlyList<float[]>?>(null);
            Calls++;
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(Vector)]);
        }

        private static float[] Vector(string text)
        {
            var words = Fold(text).Split(
                [' ', ',', '.', '?', '¿', '!', ':', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var vector = Topics.Select(t => (float)words.Count(t.Contains)).Append(0.3f).ToArray();
            var norm = (float)Math.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }

        private static string Fold(string text)
        {
            var folded = new StringBuilder();
            foreach (var c in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    folded.Append(c);
            }

            return folded.ToString();
        }
    }

    private static HarnessFixture With(TopicEmbedder embedder) => new(configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(embedder);
    });

    private static async Task PutAsync(HarnessFixture fx, string key, MemoryWrite write)
    {
        using var client = fx.Client(HarnessFixture.KgsmKey);
        var put = await client.PutAsJsonAsync(HarnessRoutes.Memory(Una, key), write, AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
    }

    private static Task<Answer<MemoryEmbedding>> EmbedAsync(HarnessFixture fx) =>
        fx.Services.GetRequiredService<LocalHarness>().EmbedMemoriesAsync("kgsm", Una, 32, CancellationToken.None);

    private static async Task<string> MessageAsync(HarnessFixture fx, string prompt)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: "c-" + id);
        await stream.ReadToEndAsync();
        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    private static MemoryWrite Flat() => new()
    {
        Summary = "Holiday flat in Cadaqués: arrival details",
        Body = "Keys in the lockbox by the door, code 4471.\nWiFi CasaMar_5G, password gaviota2026.",
        Always = false,
    };

    [Fact]
    public async Task An_entry_in_other_words_stands_beside_the_message_once_it_is_embedded()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "flat", Flat());

        var before = await MessageAsync(fx, "How do I get online at the place we're renting?");
        var embedded = await EmbedAsync(fx);
        var after = await MessageAsync(fx, "How do I get online at the place we're renting?");

        before.Should().NotContain("Saved entries", "no word of the message is the entry's and the entry has no vector yet");
        embedded.Value.Should().Be(new MemoryEmbedding(1, 0));
        after.Should().Contain("- key flat: Holiday flat in Cadaqués: arrival details (saved Friday 2026-10-09)\n")
            .And.Contain("WiFi CasaMar_5G, password gaviota2026");
    }

    [Fact]
    public async Task The_entries_put_beside_a_message_are_streamed_before_the_answer_and_kept_in_the_history()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "flat", Flat());
        await EmbedAsync(fx);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "How do I get online at the place we're renting?", conversation: "c-used");
        var frames = await stream.ReadToEndAsync();
        await using var other = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "Tell me a joke about penguins.", conversation: "c-used");
        var none = await other.ReadToEndAsync();

        var used = frames.Single(f => f.Event == FrameTypes.MemoryUsed);
        frames.IndexOf(used).Should().BeLessThan(frames.FindIndex(f => f.Event == FrameTypes.TurnFinal));
        var entries = JsonSerializer.Deserialize(used.Data.GetRawText(), AgentContractsJsonContext.Default.MemoryUsedFrame)!.Entries;
        entries.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new MemoryUse { Key = "flat", Summary = "Holiday flat in Cadaqués: arrival details", Match = MemoryMatchKinds.Meaning });
        none.Should().NotContain(f => f.Event == FrameTypes.MemoryUsed, "no entry bears on a joke about penguins");

        using var client = fx.Client(HarnessFixture.KgsmKey);
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c-used"), AgentContractsJsonContext.Default.ConversationHistory);
        var turns = history!.Entries.Where(e => e.Turn is not null).Select(e => e.Turn!).ToList();
        turns[0].Memories.Should().BeEquivalentTo(entries);
        turns[1].Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task A_question_in_another_language_finds_its_entry_and_one_about_nothing_saved_finds_none()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "locker", new MemoryWrite { Summary = "Gym locker", Body = "Locker 112 at the sports club, combination 3917.", Always = false });
        await EmbedAsync(fx);

        var spanish = await MessageAsync(fx, "¿Cuál era la combinación del candado de mi taquilla?");
        var unrelated = await MessageAsync(fx, "Tell me a joke about penguins.");

        spanish.Should().Contain("- key locker: Gym locker").And.Contain("combination 3917");
        unrelated.Should().NotContain("Saved entries");
    }

    [Fact]
    public async Task An_entry_is_embedded_again_when_its_text_changes_and_not_when_it_is_rewritten_alike()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "flat", Flat());
        (await EmbedAsync(fx)).Value.Should().Be(new MemoryEmbedding(1, 0));

        await PutAsync(fx, "flat", Flat());
        var alike = (await EmbedAsync(fx)).Value;
        await PutAsync(fx, "flat", Flat() with { Body = "WiFi CasaMar_5G, password marinada." });
        var changed = (await EmbedAsync(fx)).Value;

        alike.Should().Be(new MemoryEmbedding(0, 0));
        changed.Should().Be(new MemoryEmbedding(1, 0));
    }

    [Fact]
    public async Task Nothing_is_embedded_while_the_embedder_is_not_ready_and_a_forgotten_entry_keeps_no_vector()
    {
        var embedder = new TopicEmbedder { Ready = false };
        await using var fx = With(embedder);
        await PutAsync(fx, "flat", Flat());

        var waiting = (await EmbedAsync(fx)).Value;
        embedder.Ready = true;
        await EmbedAsync(fx);
        var store = fx.Services.GetRequiredService<IMemoryStore>();
        var held = await store.VectorsAsync(Una, "kgsm", "embeddinggemma-2-topics");
        using (var client = fx.Client(HarnessFixture.KgsmKey))
            (await client.DeleteAsync(HarnessRoutes.Memory(Una, "flat"))).EnsureSuccessStatusCode();

        waiting.Should().Be(new MemoryEmbedding(0, 1));
        held.Should().ContainSingle().Which.Key.Should().Be("flat");
        (await store.VectorsAsync(Una, "kgsm", "embeddinggemma-2-topics")).Should().BeEmpty();
    }

    [Fact]
    public void Fusing_puts_an_entry_both_searches_find_first_and_keeps_one_only_meaning_finds()
    {
        static MemoryRecord Entry(string key, string body) =>
            new(key, key, body, DateTimeOffset.UnixEpoch, "test", "kgsm", null, null, false, null, null, null);
        var both = Entry("both", "text of both");
        var words = Entry("words", "text of words");
        var meaning = Entry("meaning", "the head of the meaning entry");

        var fused = MemorySearch.Fuse(
            [new MemoryMatch(words, "…words…"), new MemoryMatch(both, "…both…")],
            [(meaning, 0.9), (both, 0.8)]);

        fused.Select(m => m.Memory.Key).Should().Equal("both", "words", "meaning");
        fused.Single(m => m.Memory.Key == "meaning").Excerpt.Should().Be("the head of the meaning entry");
        fused.Single(m => m.Memory.Key == "both").Excerpt.Should().Be("…both…");
    }
}
