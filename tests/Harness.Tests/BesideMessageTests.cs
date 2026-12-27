using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What an agent's tool says beside a message, and that a turn goes on without it.</summary>
public class BesideMessageTests
{
    private sealed class Tool(Func<CancellationToken, Task<AgentCallResult>> answer) : IAgentTools
    {
        public bool Serves(string agent) => true;

        public Task<AgentCallResult> CallAsync(AgentCall call, IAgentCallSession session, CancellationToken cancellationToken) => answer(cancellationToken);

        public Task<AgentCallResult> UndoAsync(
            string agent, string subject, string conversationId, JsonElement undo, string timeZone, IAgentCallSession session,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task TurnEndedAsync(string agent, string conversationId, string turnId) => Task.CompletedTask;
    }

    private static readonly AgentCall Call = new()
    {
        Agent = "desk", Subject = "user-1", Tool = "open_windows", Arguments = default, ConversationId = "c1", TurnId = "t1", CallId = "t1-beside",
        Attended = true, TimeZone = "UTC", TurnStartedAt = DateTimeOffset.UnixEpoch,
    };

    private static Task<string?> ReadAsync(Func<CancellationToken, Task<AgentCallResult>> answer, FakeTimeProvider? clock = null, CancellationToken stop = default) =>
        BesideMessage.ReadAsync(new Tool(answer), Call, clock ?? new FakeTimeProvider(), NullLogger.Instance, stop);

    private static Task<string?> ReadAsync(AgentCallResult answer) => ReadAsync(_ => Task.FromResult(answer));

    [Fact]
    public async Task A_tool_that_does_not_answer_within_the_limit_is_done_without()
    {
        var clock = new FakeTimeProvider();
        var read = ReadAsync(
            async stop =>
            {
                await Task.Delay(Timeout.Infinite, stop);
                return new AgentCallResult();
            },
            clock);

        read.IsCompleted.Should().BeFalse();
        clock.Advance(BesideMessage.Limit);

        (await read).Should().BeNull();
    }

    [Fact]
    public async Task A_turn_that_is_stopped_stops_waiting()
    {
        using var stop = new CancellationTokenSource();
        var read = ReadAsync(
            async stopped =>
            {
                await Task.Delay(Timeout.Infinite, stopped);
                return new AgentCallResult();
            },
            stop: stop.Token);

        await stop.CancelAsync();

        await ((Func<Task>)(() => read)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task An_error_an_empty_answer_and_a_throw_are_done_without()
    {
        (await ReadAsync(new AgentCallResult { Text = "It broke.", IsError = true })).Should().BeNull();
        (await ReadAsync(new AgentCallResult { Text = " \n" })).Should().BeNull();
        (await ReadAsync(_ => throw new InvalidOperationException("gone"))).Should().BeNull();
    }

    [Fact]
    public async Task A_long_answer_is_cut_at_a_line()
    {
        var line = new string('w', 99);
        var read = await ReadAsync(new AgentCallResult { Text = string.Join('\n', Enumerable.Repeat(line, 30)) });

        read!.Length.Should().BeLessThanOrEqualTo(BesideMessage.MostChars);
        read.Split('\n').Should().OnlyContain(l => l == line).And.HaveCount(20);
    }
}
