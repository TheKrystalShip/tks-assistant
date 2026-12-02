using System.Collections.Concurrent;

using FluentAssertions;

using TheKrystalShip.Llm.Context;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

public sealed class TokenCountCacheTests
{
    private const string Key = "prompt";

    [Fact]
    public async Task A_count_that_failed_before_it_was_awaited_is_let_go()
    {
        var failed = Task.FromException<int>(new InvalidOperationException("no render"));
        var cache = new ConcurrentDictionary<string, Task<int>>(StringComparer.Ordinal) { [Key] = failed };

        await FluentActions.Awaiting(() => TokenCountCache.AwaitAsync(cache, Key, failed, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        cache.Should().BeEmpty();
    }

    [Fact]
    public async Task A_newer_count_under_the_same_key_stays()
    {
        var failed = Task.FromException<int>(new InvalidOperationException("no render"));
        var newer = Task.FromResult(42);
        var cache = new ConcurrentDictionary<string, Task<int>>(StringComparer.Ordinal) { [Key] = newer };

        await FluentActions.Awaiting(() => TokenCountCache.AwaitAsync(cache, Key, failed, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        cache[Key].Should().BeSameAs(newer);
    }

    [Fact]
    public async Task A_count_that_fails_after_its_caller_gave_up_is_let_go()
    {
        var counting = new TaskCompletionSource<int>();
        var cache = new ConcurrentDictionary<string, Task<int>>(StringComparer.Ordinal) { [Key] = counting.Task };
        using var gaveUp = new CancellationTokenSource();
        await gaveUp.CancelAsync();

        await FluentActions.Awaiting(() => TokenCountCache.AwaitAsync(cache, Key, counting.Task, gaveUp.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        cache.Should().ContainKey(Key, "a count still running is kept for the next caller");

        counting.SetException(new InvalidOperationException("no render"));

        cache.Should().BeEmpty();
    }

    [Fact]
    public async Task A_count_that_succeeded_is_kept()
    {
        var counted = Task.FromResult(42);
        var cache = new ConcurrentDictionary<string, Task<int>>(StringComparer.Ordinal) { [Key] = counted };

        (await TokenCountCache.AwaitAsync(cache, Key, counted, CancellationToken.None)).Should().Be(42);

        cache[Key].Should().BeSameAs(counted);
    }
}
