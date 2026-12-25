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
using TheKrystalShip.Harness.Person;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What the harness makes of the memory's searches beside a message, the search itself being tks-embedding's: how an
/// excerpt is cut, and how each entry is marked by the searches that found it.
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
            var vector = new float[768];
            for (var i = 0; i < topics.Length; i++)
                vector[i] = topics[i].Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 1f : 0f;
            if (vector.All(v => v == 0f))
                vector[topics.Length] = 1f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }
    }

    private static readonly string[] Online = ["online", "wifi", "router"];

    private static HarnessFixture With(TopicEmbedder embedder, Dictionary<string, string?>? settings = null) => new(settings, configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(embedder);
    });

    private static async Task PutAsync(HarnessFixture fx, string key, string summary, string body)
    {
        using var client = fx.Client("kgsm");
        var put = await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = summary, Body = body, Always = false },
            AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
    }

    private static async Task EmbedAsync(HarnessFixture fx)
    {
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        (await harness.EmbedMemoriesAsync("kgsm", Una, 64, CancellationToken.None)).Value!.Waiting.Should().Be(0);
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

    private const string Wifi = "Network Turia_5G, password naranja-lunes-88. The router is behind the television.";

    /// <summary>What <c>recall</c> answers the model for <paramref name="query"/>.</summary>
    private static async Task<string> RecallAsync(HarnessFixture fx, string query)
    {
        await TurnAsync(fx, "Look it up.", Steps.Call(("recall", $$"""{"query":"{{query}}"}""")), Steps.Say("Done."));
        return fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;
    }

    [Fact]
    public async Task An_entry_found_by_its_title_is_shown_with_the_start_of_its_text()
    {
        await using var fx = new HarnessFixture();
        var paper = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"clause{i}"));
        await PutAsync(fx, "wifi", "Seaside flat", Wifi);
        await PutAsync(fx, "lease", "Lease of the seaside flat as we got it on the day we met at the bar by the sea to go over it all and to put our names on it", paper);

        var message = await MessageAsync(fx, "What about the seaside flat?");
        var recalled = await RecallAsync(fx, "seaside flat");

        foreach (var shown in new[] { message, recalled })
            shown.Should().Contain("- key wifi: Seaside flat (saved ").And.Contain(")\n  " + Wifi + "\n")
                .And.Contain(")\n  " + paper[..240] + "…\n  (cut here: the entry goes on. To read the rest, call the 'recall' tool with its key, lease.)\n");
    }

    [Fact]
    public async Task An_entry_found_by_words_inside_a_long_text_says_that_it_goes_on()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "lease", "Papers of the agency", "Signed with Amparo Llorens. " + string.Join(' ', Enumerable.Range(1, 60).Select(i => $"clause{i}")));

        var message = await MessageAsync(fx, "What did I agree with Amparo?");
        var recalled = await RecallAsync(fx, "Amparo");

        foreach (var shown in new[] { message, recalled })
            shown.Should().MatchRegex(@"\)\n  Signed with Amparo Llorens\. clause1 [^\n]*…\n  \(cut here: the entry goes on\. To read the rest, call the 'recall' tool with its key, lease\.\)\n");
    }

    [Fact]
    public void A_text_of_at_most_an_excerpts_length_is_shown_whole()
    {
        var entry = new MemoryRecord("bike", "Bicycle", $"Tyre to change.\n{new string('x', 224)}", DateTimeOffset.UnixEpoch, null, "kgsm");
        var text = entry.Body.Replace('\n', ' ');
        text.Length.Should().Be(RecallTool.ExcerptChars);

        RecallTool.Excerpt(new MemoryMatch(entry, "Tyre to…"), cut: true).Should().Be(text);
        RecallTool.Excerpt(new MemoryMatch(entry with { Body = entry.Body + "y" }, "Tyre to…"), cut: true).Should().StartWith("Tyre to…\n  (cut here");
    }

    [Fact]
    public void A_passage_of_a_longer_entry_says_that_the_entry_goes_on_and_a_whole_text_says_nothing()
    {
        var entry = new MemoryRecord("rules", "House rules", $"Quiet after {new string('t', 240)}.\n\nThe pool opens at ten.", DateTimeOffset.UnixEpoch, null, "kgsm");

        RecallTool.Excerpt(new MemoryMatch(entry, "The pool opens at ten.")).Should()
            .Be("The pool opens at ten.\n  (cut here: the entry goes on. To read the rest, call the 'recall' tool with its key, rules.)");
        RecallTool.Excerpt(new MemoryMatch(entry, entry.Body)).Should().Be(entry.Body.Replace("\n\n", " "));
    }

    [Fact]
    public async Task An_entry_with_no_text_says_that_it_has_none()
    {
        await using var fx = new HarnessFixture();
        await PutAsync(fx, "plain", "The seaside flat has a green door", "");
        await PutAsync(fx, "twice", "The seaside flat is on the third floor", "The seaside flat is on the third floor");

        var message = await MessageAsync(fx, "What about the seaside flat?");
        var recalled = await RecallAsync(fx, "seaside flat");

        foreach (var shown in new[] { message, recalled })
            shown.Split("\n  (no text: the line above is all of it)\n").Should().HaveCount(3);
    }

    [Fact]
    public void An_entry_of_files_alone_names_them_and_a_private_one_says_nothing_below_its_line()
    {
        var entry = new MemoryRecord("k", "Rent letter", "", DateTimeOffset.UnixEpoch, null, "kgsm", Files: [new MemoryFile("f1", TurnAttachment.Document, "rent.pdf", "application/pdf", 9)]);

        RecallTool.Excerpt(new MemoryMatch(entry, "Rent letter")).Should().Be("(no text; it holds rent.pdf)");
        RecallTool.Excerpt(new MemoryMatch(entry with { Private = true }, "Rent letter")).Should().BeNull();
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
}
