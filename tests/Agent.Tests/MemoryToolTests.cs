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

    private readonly InMemoryMemoryStore _memories = new(maxPerPerson: 3);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 20, 16, 0, 0, TimeSpan.Zero));

    private MemoryTools Tools => new(_memories, new MemoryOptions { MaxPerOwner = 3, MaxSummaryLength = 60 }, Plugin, _clock);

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

        Remember("likes factorio").Should().Be("Already saved: Likes Factorio.");
        Saved("web:alice").Should().ContainSingle();
    }

    [Fact]
    public void A_full_memory_drops_its_oldest_line_and_says_which()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember("One.");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Remember("Two.");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Remember("Three.");
        _clock.Advance(TimeSpan.FromMinutes(1));

        Remember("Four.").Should().Be("Saved: Four.\nMemory was full, so the oldest line went: One.");
        Saved("web:alice").Select(m => m.Summary).Should().BeEquivalentTo("Two.", "Three.", "Four.");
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
            .And.Contain("- The car is in the garage.").And.Contain("- The car is red.");
        Forget("boat").Should().StartWith("No saved line holds \"boat\". The saved lines:");
        Saved("web:alice").Should().HaveCount(2);
    }

    [Fact]
    public void A_turn_without_an_owner_saves_nothing_and_says_so()
    {
        Remember("Likes Factorio.").Should().StartWith("Error: this conversation has no memory attached to it");
        Forget("Factorio").Should().StartWith("Error: this conversation has no memory attached to it");
    }
}
