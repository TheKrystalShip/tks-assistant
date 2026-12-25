using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A phone's window, over a backend that refuses what does not fit as the engine there does: whatever a person sends and
/// whatever a tool brings, a turn ends in words, and the message after it is answered.
/// </summary>
public class FullWindowTests
{
    // What the window has beside the opening, in tokens.
    private const int Room = 2_400;

    private sealed class SetWindow : ILlmContextWindow
    {
        public int Current { get; set; } = 1_000_000;

        public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    }

    private static async Task<(HarnessFixture Harness, string Hash)> PhoneAsync(int memoryLines = 0)
    {
        var window = new SetWindow();
        // The review of the memory asks the same model in the background, and would take a step a test wrote for a turn.
        var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryReviewEvery"] = "0" }, configure: b => b.Services.Replace(ServiceDescriptor.Singleton<ILlmContextWindow>(window)));
        fx.Scheduler.CompletionText = "## Objective\nHelp the person with their day.\n\n## Requirements\n(none)";
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status") with { ResultLimit = 200_000 }));
        for (var i = 0; i < memoryLines; i++)
            (await fx.Client().PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", $"line-{i}"),
                new MemoryWrite { Summary = $"Fact number {i} about the person, said at about the length such a line has.", Always = true },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        var opening = (await fx.Services.GetRequiredService<ContextBreakdowns>().ReadAsync("kgsm", "user-1", "empty", default)).Value!.Tokens!.Value;
        window.Current = opening + Room;
        fx.Scheduler.Window = window.Current;
        return (fx, hash);
    }

    private static async Task<Frame> SayAsync(HarnessFixture fx, string hash, string message, params string[] results)
    {
        await using var stream = await fx.OpenTurnAsync(hash, messageId: Guid.NewGuid().ToString("n"), prompt: message);
        var all = new List<Frame>();
        foreach (var text in results)
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            all.AddRange([.. before, called]);
            (await fx.PostResultAsync(all.First(f => f.Type == FrameTypes.TurnAdmitted).Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = text }))
                .EnsureSuccessStatusCode();
        }

        all.AddRange(await stream.ReadToEndAsync());
        return all[^1];
    }

    private static void ShouldSay(Frame end, string text)
    {
        end.Type.Should().Be(FrameTypes.TurnFinal);
        end.Str("text").Should().Be(text);
    }

    private static string Words(int characters) => string.Concat(Enumerable.Repeat("some words the person pasted ", (characters / 29) + 1))[..characters];

    [Theory]
    [InlineData(20_000)]
    [InlineData(200_000)]
    public async Task A_message_longer_than_the_window_is_answered_by_a_sentence_and_the_next_one_works(int characters)
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;

        var end = await SayAsync(fx, hash, Words(characters));

        end.Type.Should().Be(FrameTypes.TurnError);
        end.Str("message").Should().Be(ContextExceededException.MessageTooLong);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        ShouldSay(await SayAsync(fx, hash, "hello"), "Hello.");
        fx.Scheduler.Enqueue(Steps.Say("Still here."));
        ShouldSay(await SayAsync(fx, hash, "are you there?"), "Still here.");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains($"its first 600 of {characters:N0} characters"));
    }

    [Fact]
    public async Task A_message_that_only_just_fits_leaves_the_next_one_room()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Say("Read."));
        ShouldSay(await SayAsync(fx, hash, Words((Room - 150) * 3)), "Read.");

        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        ShouldSay(await SayAsync(fx, hash, "hello"), "Hello.");
    }

    [Fact]
    public async Task A_result_longer_than_the_window_is_read_as_far_as_it_fits()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"bins"}""")), Steps.Say("It is long."));

        ShouldSay(await SayAsync(fx, hash, "What does it say?", Words(150_000)), "It is long.");

        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        ShouldSay(await SayAsync(fx, hash, "hello"), "Hello.");
        fx.Scheduler.Refused.Should().Be(0);
    }

    [Fact]
    public async Task A_long_conversation_with_a_full_memory_goes_on()
    {
        var (fx, hash) = await PhoneAsync(memoryLines: 24);
        await using var harness = fx;

        for (var turn = 0; turn < 20; turn++)
        {
            fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"bins"}""")), Steps.Say($"Reply {turn}. " + Words(900)));
            ShouldSay(await SayAsync(fx, hash, $"Question {turn}. " + Words(300), Words(2_500)), $"Reply {turn}. " + Words(900));
        }

        fx.Scheduler.Refused.Should().Be(0);
    }

    // The harness counts less than the engine does, so a request it lets through is refused.
    [Fact]
    public async Task A_refused_request_is_made_smaller_and_sent_once_more()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"bins"}""")), Steps.Say("Read."));
        ShouldSay(await SayAsync(fx, hash, "read it", Words(3_000)), "Read.");
        fx.Scheduler.Weight = 1.35;
        fx.Scheduler.Enqueue(Steps.Say("Yes."));

        ShouldSay(await SayAsync(fx, hash, "is that all?"), "Yes.");

        fx.Scheduler.Refused.Should().Be(1);
    }

    [Fact]
    public async Task A_request_refused_twice_ends_in_a_sentence_and_the_next_message_works()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Say("Read."));
        ShouldSay(await SayAsync(fx, hash, "read it"), "Read.");
        fx.Scheduler.Weight = 5;

        var end = await SayAsync(fx, hash, "is that all?");

        end.Type.Should().Be(FrameTypes.TurnError);
        end.Str("message").Should().Be(ContextExceededException.UserMessage);
        fx.Scheduler.Weight = 1;
        fx.Scheduler.Enqueue(Steps.Say("Yes."));
        ShouldSay(await SayAsync(fx, hash, "and now?"), "Yes.");
    }

    [Fact]
    public async Task A_reply_the_window_cut_off_goes_on_once_room_is_made()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Say("Before. " + Words(3_000)));
        await SayAsync(fx, hash, "tell me something long");
        fx.Scheduler.Enqueue(Steps.SayUntilFull("One, two, "), Steps.Say("three."));

        ShouldSay(await SayAsync(fx, hash, "count"), "One, two, three.");
    }

    [Fact]
    public async Task A_reply_no_room_can_be_made_for_stands_as_far_as_it_goes()
    {
        var (fx, hash) = await PhoneAsync();
        await using var harness = fx;
        var written = Words(Room * 3).Trim();
        fx.Scheduler.Enqueue(Steps.SayUntilFull(written));

        ShouldSay(await SayAsync(fx, hash, "count to two thousand"), written + "\n\n" + new LlmAgentOptions().WindowFullNote);

        fx.Scheduler.Enqueue(Steps.Say("56."));
        ShouldSay(await SayAsync(fx, hash, "what is seven times eight?"), "56.");
    }
}
