using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;
using NSubstitute.ExceptionExtensions;

using TheKrystalShip.Agent.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>A conversation is compacted when the backend says it is nearly full, and never on a guess.</summary>
public sealed class ContextCompactionTests
{
    private readonly IConversationCompactor _compactor = Substitute.For<IConversationCompactor>();

    private Task<bool> RunAsync(LlmUsage? usage, int atPercent = 70) =>
        ContextCompaction.CompactIfFullAsync(_compactor, "cinema", "room:1", "cinema-family", usage, atPercent, NullLogger.Instance);

    [Fact]
    public async Task A_window_past_the_threshold_is_compacted()
    {
        _compactor.CompactAsync("cinema", "room:1", "cinema-family", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new CompactionOutcome(true, 12, "They were watching Heat.")));

        (await RunAsync(new LlmUsage(5_700, 100, 8_192))).Should().BeTrue();
    }

    [Theory]
    [InlineData(true, 100, 8_192, 70)]   // below the threshold
    [InlineData(false, 0, 0, 70)]        // no usage reported
    [InlineData(true, 8_000, 8_192, 0)]  // switched off
    public async Task Nothing_is_compacted_short_of_a_measured_full_window(bool reported, int used, int window, int at)
    {
        (await RunAsync(reported ? new LlmUsage(used, 0, window) : null, at)).Should().BeFalse();

        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_compaction_that_fails_or_throws_is_swallowed()
    {
        _compactor.CompactAsync("cinema", "room:1", "cinema-family", Arg.Any<CancellationToken>()).Returns(Result.Failure<CompactionOutcome>("model down"));
        (await RunAsync(new LlmUsage(8_000, 0, 8_192))).Should().BeFalse();

        _compactor.CompactAsync("cinema", "room:1", "cinema-family", Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("gone"));
        (await RunAsync(new LlmUsage(8_000, 0, 8_192))).Should().BeFalse();
    }
}
