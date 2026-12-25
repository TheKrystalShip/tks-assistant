using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A message that only makes sense after the one before it ("and the phone number?") finds the saved entry the two are about, with the whole
/// passage that fits them, and a message that is no follow-up reads what it reads alone.
/// </summary>
public class MemoryFollowUpTests
{
    private const string Una = "user-1";

    private const string Asked = "When does my car insurance end?";

    /// <summary>
    /// An embedder that places a text by the topics it names, one dimension per topic and one more for a text that names none, and
    /// keeps the queries it was asked for.
    /// </summary>
    private sealed class TopicEmbedder : ITextEmbedder
    {
        private static readonly string[] Topics = ["insurance", "dentist", "library"];

        private readonly List<string> _queries = [];

        public string? Model => "embeddinggemma-2-topics";

        public bool Ready { get; set; } = true;

        /// <summary>The queries made of two messages, as they were written.</summary>
        public IReadOnlyList<string> Together
        {
            get
            {
                lock (_queries)
                    return [.. _queries.Where(q => q.Contains('\n', StringComparison.Ordinal))];
            }
        }

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            if (!Ready)
                return Task.FromResult<IReadOnlyList<float[]>?>(null);
            lock (_queries)
                _queries.AddRange(texts.Where(t => t.Contains("| query: ", StringComparison.Ordinal)).Select(t => t[(t.IndexOf("| query: ", StringComparison.Ordinal) + 9)..]));
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(Vector)]);
        }

        private static float[] Vector(string text)
        {
            var vector = new float[768];
            for (var i = 0; i < Topics.Length; i++)
                vector[i] = text.Contains(Topics[i], StringComparison.OrdinalIgnoreCase) ? 1f : 0f;
            if (vector.All(v => v == 0f))
                vector[Topics.Length] = 1f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }
    }

    private static HarnessFixture With(TopicEmbedder embedder, Dictionary<string, string?>? settings = null) => new(settings, configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton<ITextEmbedder>(embedder);
    });

    private static async Task PutAsync(HarnessFixture fx, string key, string summary, string body, bool always = false)
    {
        using var client = fx.Client("kgsm");
        var put = await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = summary, Body = body, Always = always }, AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
        await fx.Services.GetRequiredService<LocalHarness>().EmbedMemoriesAsync("kgsm", Una, 32, CancellationToken.None);
    }

    /// <summary>Says each message in one conversation; answers the last as the model read it.</summary>
    private static async Task<string> SayAsync(HarnessFixture fx, params string[] messages)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var conversation = "c-" + Guid.NewGuid().ToString("N");
        foreach (var message in messages)
        {
            await using var stream = await fx.OpenTurnAsync(hash, messageId: Guid.NewGuid().ToString("N"), prompt: message, conversation: conversation);
            await stream.ReadToEndAsync();
        }

        return fx.Scheduler.Requests.Last().Messages[^1].Content;
    }

    /// <summary>A paper longer than what is shown beside an ordinary message, with what a follow-up asks at its end.</summary>
    private const string Policy =
        "Harbourline motor insurance, policy HL-2281. Vehicle WX19 KTO. Comprehensive cover, two named drivers, up to 8,000 miles a year. "
        + "Starts 14 February 2026 and ends 13 February 2027 at midnight. It renews by itself unless you tell us otherwise two weeks before. "
        + "To report an accident, ring 0117 496 0144 at any hour.";

    [Fact]
    public async Task A_follow_up_reads_the_whole_passage_of_the_entry_the_message_before_was_about()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "policy", "Car papers", Policy);

        var asked = await SayAsync(fx, Asked);
        var followed = await SayAsync(fx, Asked, "and who do I call?");

        asked.Should().Contain("- key policy: Car papers").And.NotContain("0117 496 0144", "beside an ordinary message an excerpt is cut");
        followed.Should().Be(
            "and who do I call?\n\n<system-reminder>\nThe current time is 2026-10-09 14:03 +00:00 (Friday).\n"
            + "Saved entries that may bear on this message, best match first. Use one only when it bears on the request; to read all of one, "
            + "call the 'recall' tool with its key.\n"
            + "- key policy: Car papers (saved Friday 2026-10-09)\n  " + Policy + "\n</system-reminder>");
    }

    [Fact]
    public async Task An_entry_that_shares_a_chance_word_with_the_follow_up_does_not_hide_the_one_it_is_about()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "policy", "Car papers", Policy);
        await PutAsync(fx, "library", "Library card", "Card number 2904 1187.");

        var alone = await SayAsync(fx, "and the number?");
        var followed = await SayAsync(fx, Asked, "and the number?");

        alone.Should().Contain("- key library:").And.NotContain("- key policy:");
        followed.Should().Contain("0117 496 0144").And.Contain("- key library:");
        followed.IndexOf("- key policy:", StringComparison.Ordinal).Should().BeLessThan(followed.IndexOf("- key library:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_entry_like_the_follow_up_alone_does_not_hide_the_one_it_is_about()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "policy", "Car papers", Policy);
        // Alike in meaning alone: neither names a topic.
        await PutAsync(fx, "wifi", "Router code", "Kestrel-41");

        var alone = await SayAsync(fx, "and who do I call?");
        var followed = await SayAsync(fx, Asked, "and who do I call?");

        alone.Should().Contain("- key wifi:").And.NotContain("- key policy:");
        followed.Should().Contain("0117 496 0144");
        followed.IndexOf("- key policy:", StringComparison.Ordinal).Should().BeLessThan(followed.IndexOf("- key wifi:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_entry_a_follow_up_is_about_takes_a_place_within_the_limit()
    {
        await using var fx = With(new TopicEmbedder(), new() { ["Harness:MemoryMatchLimit"] = "1" });
        await PutAsync(fx, "policy", "Car papers", Policy);
        await PutAsync(fx, "library", "Library card", "Card number 2904 1187.");

        var followed = await SayAsync(fx, Asked, "and the number?");

        followed.Should().Contain("- key policy:").And.NotContain("- key library:");
    }

    [Fact]
    public async Task A_passage_that_stands_in_the_conversation_is_not_written_again()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "short", "Car papers", "Insurance until 13 February. Ring 0117 496 0144.");
        await PutAsync(fx, "tooth", "Dentist on Tuesday", "");

        var whole = await SayAsync(fx, "How long is the insurance good for?");
        var again = await SayAsync(fx, "How long is the insurance good for?", "and who do I call?");
        var title = await SayAsync(fx, "Is it the dentist on Tuesday?", "and where?");

        whole.Should().Contain("Ring 0117 496 0144.");
        again.Should().NotContain("Saved entries");
        title.Should().NotContain("Saved entries");
    }

    [Fact]
    public async Task A_passage_a_follow_up_read_whole_is_not_written_again_for_the_next()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "policy", "Car papers", Policy);

        // The message before the last names the insurance again, so the last follows up on it.
        await SayAsync(fx, Asked, "and who do I call?", "when do I ring about the insurance?", "and if I need to?");

        fx.Scheduler.Requests.Last().Messages.Count(m => m.Content.Contains("0117 496 0144", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task An_answer_to_the_assistant_and_a_message_of_many_words_are_searched_once()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "policy", "Car papers", Policy);

        var thanks = await SayAsync(fx, Asked, "Perfect, thanks a lot!");
        var other = await SayAsync(fx, Asked, "what films are playing in town tomorrow evening?");

        thanks.Should().NotContain("Saved entries");
        other.Should().NotContain("Saved entries");
        embedder.Together.Should().BeEmpty();
    }

    [Fact]
    public async Task A_follow_up_is_read_with_the_last_message_alone()
    {
        var embedder = new TopicEmbedder();
        await using var fx = With(embedder);
        await PutAsync(fx, "policy", "Car papers", Policy);

        var followed = await SayAsync(fx, Asked, "what films are playing in town tomorrow evening?", "and on Sunday?");

        followed.Should().NotContain("Saved entries");
        embedder.Together.Should().Equal("what films are playing in town tomorrow evening?\nand on Sunday?");
    }

    [Fact]
    public async Task An_entry_every_turn_reads_is_not_shown_again_by_a_follow_up()
    {
        await using var fx = With(new TopicEmbedder());
        await PutAsync(fx, "line", "The insurance ends on 13 February", "", always: true);

        (await SayAsync(fx, Asked, "and who do I call?")).Should().NotContain("Saved entries");
    }

    [Fact]
    public async Task Switched_off_or_without_a_model_a_follow_up_finds_what_it_finds_alone()
    {
        var embedder = new TopicEmbedder();
        await using var off = With(embedder, new() { ["Harness:MemoryFollowUps"] = "false" });
        await PutAsync(off, "policy", "Car papers", Policy);
        var unready = new TopicEmbedder();
        await using var without = With(unready);
        await PutAsync(without, "policy", "Car papers", Policy);
        unready.Ready = false;

        (await SayAsync(off, Asked, "and who do I call?")).Should().NotContain("Saved entries");
        (await SayAsync(without, Asked, "and who do I call?")).Should().NotContain("Saved entries");
        embedder.Together.Should().BeEmpty();
    }

    [Theory]
    [InlineData("and the phone number?", true)]
    [InlineData("where is it again?", true)]
    [InlineData("ok, and when is it?", true)]
    [InlineData("no la troba", true)]
    [InlineData("¿y el teléfono?", true)]
    [InlineData("¿cuánto cuesta?", true)]
    [InlineData("¿y cua\u0301ndo es la u\u0301ltima?", true)]
    [InlineData("i si em quedo tirada a la carretera?", false)]
    [InlineData("set a timer for ten minutes", false)]
    [InlineData("thanks!", false)]
    [InlineData("Yes, do it", false)]
    [InlineData("ok thank you so much", false)]
    [InlineData("vale, muchas gracias", false)]
    [InlineData("sí, hazlo", false)]
    [InlineData("perfecte, gràcies", false)]
    [InlineData("gra\u0300cies!", false)]
    [InlineData("no, deixa-ho", false)]
    [InlineData("d'acord", false)]
    public void A_follow_up_holds_few_words_that_say_what_it_is_about_and_is_more_than_an_answer(string message, bool may) =>
        MemoryMatches.MayFollowUp(message).Should().Be(may);

    private static ConversationTurnRecord Turn(string prompt, string? final = "Done.", TurnSource? source = null, string? steer = null) => new()
    {
        ConversationId = "c",
        StartedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = DateTimeOffset.UnixEpoch,
        UserPrompt = prompt,
        Reminder = $"beside {prompt}",
        SystemPromptHash = "h",
        Tools = [],
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = final,
        Source = source,
        Steers = steer is null ? null : [new TurnSteer(steer, null, DateTimeOffset.UnixEpoch, 0)],
    };

    private static readonly TurnSource Wake = new(InputSources.Monitor, "m1", "The oven");

    [Fact]
    public void The_message_before_is_the_last_the_person_wrote()
    {
        TurnReminder.Before(null).Should().BeNull();
        TurnReminder.Before([]).Should().BeNull();
        TurnReminder.Before([Turn("first"), Turn("second")])!.Text.Should().Be("second");
        TurnReminder.Before([Turn("first", steer: "wait, the other one")])!.Text.Should().Be("wait, the other one");
        TurnReminder.Before([Turn("first"), Turn("", source: null)])!.Text.Should().Be("first", "a continuation holds no message");
        TurnReminder.Before([Turn("first"), Turn("second")])!.Reminders.Should().Equal("beside first", "beside second");
    }

    [Fact]
    public void A_wake_or_a_report_is_never_the_message_before_and_one_that_told_something_ends_the_follow_up()
    {
        TurnReminder.Before([Turn("first"), Turn("The oven is hot.", source: Wake)]).Should().BeNull();
        TurnReminder.Before([Turn("first"), Turn("report", source: new TurnSource(InputSources.SubagentReport, "s1", "Look it up"))]).Should().BeNull();
        TurnReminder.Before([Turn("first"), Turn("The oven is cold.", SilentReply.Marker, Wake)])!.Text.Should().Be("first", "nobody was told anything");
        TurnReminder.Before([Turn("The oven is hot.", source: Wake, steer: "which oven?")])!.Text.Should().Be("which oven?");
    }
}
