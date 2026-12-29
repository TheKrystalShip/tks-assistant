using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Runs the conversations' monitors on this host: each round fires the clocks and ends that are due and reads the event
/// monitors (<see cref="MonitorBook.RoundAsync"/>), then calls each due poll's read tool on the agent's server as the person,
/// asking nobody anything, and gives the book the answer. It sleeps until the next thing falls due, at most a minute, and
/// looks again whenever a monitor is made, stops or wakes, or a person's access is back.
/// </summary>
public sealed class MonitorDriver : BackgroundService
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(1);

    private readonly MonitorBook _book;
    private readonly IAgentTools _tools;
    private readonly AgentHeaders _headers;
    private readonly IOptions<AssistantOptions> _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<MonitorDriver> _logger;
    private readonly SemaphoreSlim _asked = new(0);
    private readonly SemaphoreSlim _pass = new(1, 1);

    internal MonitorDriver(
        MonitorBook book, IAgentTools tools, AgentLinks links, AgentHeaders headers, IOptions<AssistantOptions> options, TimeProvider clock,
        ILogger<MonitorDriver> logger)
    {
        _book = book;
        _tools = tools;
        _headers = headers;
        _options = options;
        _clock = clock;
        _logger = logger;
        links.LookAgain += agent => _ = LookNowAsync(agent);
    }

    private async Task LookNowAsync(string agent)
    {
        try
        {
            await _book.LookNowAsync(agent, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The monitors of {Agent} could not be had to look", agent);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Value.Background)
            return;

        void Ask() => _asked.Release();
        void AskPerson(string _) => _asked.Release();
        _book.Changed += Ask;
        _headers.Resumed += AskPerson;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = _clock.GetUtcNow();
                var next = await PassAsync(now, stoppingToken);
                var wait = next is { } due && due - _clock.GetUtcNow() is var left && left < Longest ? left : Longest;
                if (wait < TimeSpan.FromSeconds(1))
                    wait = TimeSpan.FromSeconds(1);
                using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(wait, _clock, round.Token), _asked.WaitAsync(round.Token));
                await round.CancelAsync();
                while (_asked.CurrentCount > 0)
                    await _asked.WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _book.Changed -= Ask;
            _headers.Resumed -= AskPerson;
        }
    }

    /// <summary>
    /// One round of the monitors as of <paramref name="now"/>, its polls called and answered; answers when the next thing
    /// falls due. Public so a behaviour suite, whose clock stands still, runs a round at a time it chooses.
    /// </summary>
    public async Task<DateTimeOffset?> PassAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken);
        try
        {
            var round = await _book.RoundAsync(now, cancellationToken);
            foreach (var poll in round.Polls)
            {
                try
                {
                    var read = await ReadAsync(poll, cancellationToken);
                    await _book.AnswerAsync(poll.Plugin, poll.MonitorId, read, now, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not poll monitor {Monitor} of {Agent}", poll.MonitorId, poll.Plugin);
                }
            }

            return round.Polls.Count > 0 ? now : round.NextAt;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not run the monitors");
            return null;
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task<MonitorRead> ReadAsync(MonitorPoll poll, CancellationToken cancellationToken)
    {
        if (!_tools.Serves(poll.Plugin))
            return new MonitorRead("The agent's server is not reached from here.", true);
        var result = await _tools.CallAsync(
            new AgentCall
            {
                Agent = poll.Plugin,
                Subject = poll.Subject,
                Tool = poll.Tool,
                Arguments = poll.Arguments,
                ConversationId = poll.ConversationId,
                TurnId = "monitor_" + poll.MonitorId,
                CallId = "monitor_" + Guid.NewGuid().ToString("N"),
                Attended = false,
                TimeZone = poll.Zone,
                TurnStartedAt = DateTimeOffset.UtcNow,
            },
            new NoSession(),
            cancellationToken);
        return new MonitorRead(result.Text, result.IsError || result.Suspended) { Progress = result.Progress };
    }

    // A poll asks nobody anything: a read tool that wants a permission is refused.
    private sealed class NoSession : IAgentCallSession
    {
        public void Progress(string text)
        {
        }

        public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken) =>
            Task.FromResult(PermissionReplies.Reject);
    }
}
