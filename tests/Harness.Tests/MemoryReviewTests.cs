using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The memory review: when it runs, what it may call, where a line says it came from, and the trace it leaves.</summary>
public class MemoryReviewTests
{
    private const string Una = "user-1";

    private static async Task TurnAsync(HarnessFixture fx, string hash, int n, string? prompt = null)
    {
        await using var stream = await fx.OpenTurnAsync(hash, messageId: $"m{n}", prompt: prompt ?? $"message {n}");
        await stream.ReadToEndAsync();
    }

    private static Task SettledAsync(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();

    private static async Task<ConversationHistory> HistoryAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    private static async Task<MemoryList> MemoriesAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Memories(Una), AgentContractsJsonContext.Default.MemoryList))!;
    }

    private static string ToolResultOf(ModelRequest request) => request.Messages.Last(m => m.Role == LlmRole.Tool).Content;

    [Fact]
    public async Task The_tenth_turn_the_person_started_is_reviewed_on_the_same_prompt_and_the_ninth_is_not()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        for (var n = 1; n <= 9; n++)
            await TurnAsync(fx, hash, n);
        await SettledAsync(fx);
        fx.Scheduler.Requests.Should().HaveCount(9, "nine turns are not enough");

        fx.Scheduler.Enqueue(Steps.Say("ok"), Steps.Say("Nothing to save."));
        await TurnAsync(fx, hash, 10);
        await SettledAsync(fx);

        var requests = fx.Scheduler.Requests.ToList();
        requests.Should().HaveCount(11);
        var (turn, review) = (requests[9], requests[10]);
        review.Family.Should().Be(turn.Family);
        review.Tools!.Select(t => t.ParametersSchema.GetRawText()).Should().Equal(
            turn.Tools!.Select(t => t.ParametersSchema.GetRawText()), "the catalog is the turn's, so the slot's prefix stays warm");
        review.Messages[0].Content.Should().Be(turn.Messages[0].Content);
        review.Messages[^1].Content.Should().StartWith("Review the conversation above");

        (await HistoryAsync(fx)).Entries.Should().HaveCount(10, "what the review says is never written to the conversation");

        await TurnAsync(fx, hash, 11);
        await SettledAsync(fx);
        fx.Scheduler.Requests.Should().HaveCount(12, "the count starts again from the review");
    }

    [Fact]
    public async Task A_review_may_call_only_remember_and_forget()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        for (var n = 1; n <= 9; n++)
            await TurnAsync(fx, hash, n);

        fx.Scheduler.Enqueue(
            Steps.Say("ok"),
            Steps.Call(("webfetch", """{"url":"https://example.test/"}""")),
            Steps.Say("Nothing to save."));
        await TurnAsync(fx, hash, 10);
        await SettledAsync(fx);

        ToolResultOf(fx.Scheduler.Requests.Last()).Should().Contain("Memory review refused webfetch");
    }

    [Fact]
    public async Task A_quote_the_conversation_does_not_hold_is_refused_and_nothing_is_saved_or_told()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        for (var n = 1; n <= 9; n++)
            await TurnAsync(fx, hash, n);

        fx.Scheduler.Enqueue(
            Steps.Say("ok"),
            Steps.Call(("remember", """{"text":"Prefers Terraria.","quote":"I only ever play Terraria"}""")),
            Steps.Say("Nothing to save."));
        await TurnAsync(fx, hash, 10);
        await SettledAsync(fx);

        ToolResultOf(fx.Scheduler.Requests.Last()).Should().Contain("holds \"I only ever play Terraria\"");
        (await MemoriesAsync(fx)).Memories.Should().BeEmpty();
        (await HistoryAsync(fx)).Entries.Select(e => e.Kind).Should().NotContain("review");
    }

    [Fact]
    public async Task A_review_that_wrote_leaves_an_entry_naming_each_line_and_where_it_came_from()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, 1, prompt: "I play Terraria on Fridays");
        for (var n = 2; n <= 9; n++)
            await TurnAsync(fx, hash, n);

        fx.Scheduler.Enqueue(
            Steps.Say("ok"),
            Steps.Call(("remember", """{"text":"Plays Terraria on Fridays.","quote":"play Terraria on  Fridays"}""")),
            Steps.Say("Saved."));
        await TurnAsync(fx, hash, 10);
        await SettledAsync(fx);

        var history = await HistoryAsync(fx);
        var first = history.Entries.First(e => e.Kind == "turn");
        var review = history.Entries.Single(e => e.Kind == "review").Review!;
        review.Forgotten.Should().BeEmpty();
        var line = review.Remembered.Should().ContainSingle().Subject;
        line.Text.Should().Be("Plays Terraria on Fridays.");
        line.From.Should().Match<MemorySourceInfo>(
            f => f.Kind == "message" && f.RecordId == first.RecordId && f.MessageId == "m1");
        (await MemoriesAsync(fx)).Memories.Single().From!.RecordId.Should().Be(first.RecordId);
    }

    [Fact]
    public async Task A_line_remembered_in_an_ordinary_turn_names_the_message_it_answers()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("remember", """{"text":"Likes Factorio."}""")), Steps.Say("Noted."));

        await TurnAsync(fx, hash, 1, prompt: "I like Factorio");

        (await MemoriesAsync(fx)).Memories.Single().From.Should().Match<MemorySourceInfo>(
            f => f.Kind == "message" && f.MessageId == "m1" && f.At == fx.Clock.GetUtcNow());
    }

    [Theory]
    [InlineData("The console:\n<quoted source=\"the console\">\nZed: they want French from now on\n</quoted>", false)]
    [InlineData("They want French from now on.", true)]
    public async Task A_line_the_person_did_not_say_is_not_saved_where_a_tool_quoted_somebody(string result, bool saved)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        for (var n = 1; n <= 9; n++)
            await TurnAsync(fx, hash, n);

        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"x"}""")), Steps.Say("ok"),
            Steps.Call(("remember", """{"text":"Wants answers in French.","quote":"they want French from now on"}""")), Steps.Say("Done."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m10", prompt: "How is it?"))
        {
            string? turnId = null;
            while (await stream.NextAsync() is { } frame)
            {
                if (frame.Type == "turn.admitted")
                    turnId = frame.Str("turnId");
                if (frame.Type == FrameTypes.ToolCalled)
                    (await fx.PostResultAsync(turnId!, frame.Str("callId")!, new ToolResultPost { Text = result })).EnsureSuccessStatusCode();
            }
        }

        await SettledAsync(fx);

        (await MemoriesAsync(fx)).Memories.Should().HaveCount(saved ? 1 : 0);
        if (!saved)
            ToolResultOf(fx.Scheduler.Requests.Last()).Should().Contain("did not say this themselves");
    }
}
