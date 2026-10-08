using FluentAssertions;

using NSubstitute;
using NSubstitute.ExceptionExtensions;

using TheKrystalShip.Llm.Infrastructure;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

public class RetryingToolDispatcherTests
{
    private static readonly LlmToolCall Call = new(new Tool("fetch_page"), ToolArguments.Empty);

    private readonly IToolDispatcher _inner = Substitute.For<IToolDispatcher>();

    private RetryingToolDispatcher Create(int attempts = 3) => new(_inner, attempts, initialDelayMs: 1);

    [Fact]
    public async Task ATransientFailure_IsRetried_UntilItSucceeds()
    {
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException<ToolOutput>(new HttpRequestException("reset")),
                _ => Task.FromResult<ToolOutput>("fetched"));

        var output = await Create().ExecuteAsync(Call);

        output.Summary.Should().Be("fetched");
        await _inner.Received(2).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATransientFailureThatOutlastsTheAttempts_ReturnsTextCarryingTheCause()
    {
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("upstream timed out"));

        var output = await Create(attempts: 3).ExecuteAsync(Call);

        output.Summary.Should().StartWith("Error:")
            .And.Contain("fetch_page").And.Contain("3 attempts").And.Contain("upstream timed out");
        await _inner.Received(3).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailureThatIsNotTransient_IsNotRetried_AndNamesItsCause()
    {
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("bad state"));

        var output = await Create().ExecuteAsync(Call);

        output.Summary.Should().StartWith("Error:").And.Contain("fetch_page").And.Contain("bad state");
        await _inner.Received(1).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACancellationFromTheCallersToken_IsNeverRetried_AndIsRethrown()
    {
        using var cts = new CancellationTokenSource();
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromCanceled<ToolOutput>(cts.Token);
            });

        var run = async () => await Create().ExecuteAsync(Call, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        await _inner.Received(1).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACancellationNotFromTheCallersToken_IsATimeoutInsideTheTool_AndIsRetried()
    {
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException<ToolOutput>(new TaskCanceledException("tool timed out")),
                _ => Task.FromResult<ToolOutput>("fetched"));

        var output = await Create().ExecuteAsync(Call, CancellationToken.None);

        output.Summary.Should().Be("fetched");
        await _inner.Received(2).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACancellationDuringTheBackoff_EndsTheWaitAndIsRethrown()
    {
        using var cts = new CancellationTokenSource();
        _inner.ExecuteAsync(Call, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException<ToolOutput>(new HttpRequestException("reset"));
            });

        var run = async () => await new RetryingToolDispatcher(_inner, 3, initialDelayMs: 60_000)
            .ExecuteAsync(Call, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        await _inner.Received(1).ExecuteAsync(Call, Arg.Any<CancellationToken>());
    }
}
