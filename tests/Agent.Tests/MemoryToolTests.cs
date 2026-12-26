using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The two memory tools as the model meets them: a line of free text saved, and a line removed by words from it.
/// Every refusal says what to do instead, because a refusal that does not gets the identical call re-sent.
/// </summary>
public sealed class MemoryToolTests
{
    private static readonly MemoryToolNames Names = new("remember", "forget");

    private const string Plugin = "kgsm";

    private readonly InMemoryMemoryStore _memories = new();

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 20, 16, 0, 0, TimeSpan.Zero));

    private MemoryTools Tools => new(_memories, _memories, new MemoryOptions { MaxSummaryLength = 60 }, Plugin, _clock);

    // The in-memory store completes every call before it returns, so a test can read the answer directly.
    private string Remember(string? text) =>
        Tools.RememberAsync(Call("remember", text), Names).GetAwaiter().GetResult().Summary;

    private string Forget(string? text) =>
        Tools.ForgetAsync(Call("forget", text), Names).GetAwaiter().GetResult().Summary;

    private static LlmToolCall Call(string name, string? text) =>
        LlmToolCall.Create(new Tool(name), new Dictionary<string, string?> { ["text"] = text });

    private IReadOnlyList<MemoryRecord> Saved(string owner) => _memories.ListAsync(owner, Plugin).GetAwaiter().GetResult();

    [Fact]
    public void A_line_is_saved_for_the_turns_owner_as_written()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        Remember("  Their sister Ana's   birthday is 2 May. ").Should().Be("Saved: Their sister Ana's birthday is 2 May.");

        var line = Saved("web:alice").Should().ContainSingle().Subject;
        line.Summary.Should().Be("Their sister Ana's birthday is 2 May.");
        line.Origin.Should().Be("web:alice", "a line the model saved is sourced to the conversation's owner");
        line.Plugin.Should().Be(Plugin);
        Saved("web:bob").Should().BeEmpty();
    }

    [Fact]
    public void The_same_line_again_is_already_saved()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("Likes Factorio.");

        var standing = Saved("web:alice").Should().ContainSingle().Subject;
        Remember("likes factorio").Should().Be($"Already saved: Likes Factorio. (key {standing.Key})");
        Saved("web:alice").Should().ContainSingle();
    }

    [Fact]
    public async Task A_line_whose_last_day_has_passed_is_saved_anew_when_it_holds_again()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("Lives in Girona.");
        await _memories.WriteAsync("web:alice", Saved("web:alice").Single() with { Until = new DateOnly(2026, 11, 19) });

        Remember("Lives in Girona.").Should().Be("Saved: Lives in Girona.");

        Saved("web:alice").Select(l => l.Until).Should().BeEquivalentTo(new DateOnly?[] { null, new DateOnly(2026, 11, 19) });
    }

    [Fact]
    public void Nothing_is_dropped_to_make_room()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        for (var i = 0; i < 100; i++)
        {
            Remember($"Line {i}.").Should().Be($"Saved: Line {i}.");
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        Saved("web:alice").Should().HaveCount(100);
    }

    [Fact]
    public void A_missing_or_long_line_is_refused_saying_what_to_write()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        Remember(null).Should().StartWith("Error: remember needs text");
        Remember(new string('x', 61)).Should().Contain("at most 60").And.Contain("shorter");
        Saved("web:alice").Should().BeEmpty();
    }

    [Fact]
    public void Forget_removes_the_one_line_holding_the_words()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("The car is in the garage.");
        Remember("Likes Factorio.");

        Forget("in the GARAGE").Should().Be("Forgotten: The car is in the garage.");
        Saved("web:alice").Select(m => m.Summary).Should().Equal("Likes Factorio.");
    }

    [Fact]
    public void Forget_with_words_in_several_lines_or_in_none_lists_them()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("The car is in the garage.");
        Remember("The car is red.");

        Forget("the car").Should().StartWith("Several saved lines hold \"the car\"")
            .And.Contain("- The car is in the garage. (key ").And.Contain("- The car is red. (key ");
        Forget("car garage boat").Should().StartWith("No saved line holds \"car garage boat\". The nearest saved lines:")
            .And.Contain("garage");
        Forget("boat").Should().StartWith("No saved line holds \"boat\". The newest saved lines:").And.Contain("- The car is red.");
        Saved("web:alice").Should().HaveCount(2);
    }

    [Fact]
    public void Forget_takes_the_key_a_listing_gave()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("The car is in the garage.");
        Remember("The car is red.");
        var key = Saved("web:alice").Single(m => m.Summary == "The car is red.").Key;

        Forget(key).Should().Be("Forgotten: The car is red.");
        Saved("web:alice").Select(m => m.Summary).Should().Equal("The car is in the garage.");
    }

    [Fact]
    public void A_turn_without_an_owner_saves_nothing_and_says_so()
    {
        Remember("Likes Factorio.").Should().StartWith("Error: this conversation has no memory attached to it");
        Forget("Factorio").Should().StartWith("Error: this conversation has no memory attached to it");
    }
}
