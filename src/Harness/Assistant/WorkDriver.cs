using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Starts the work an agent's conversations hold, itself, under the person's grant: a queued message whose turn is due, a
/// schedule's wake (after running its <c>if</c> or <c>until</c> check, which calls the agent's read tool as the person
/// and no model), and a turn the harness left unfinished. It looks when asked to, and every
/// <see cref="AssistantOptions.WorkInterval"/>.
/// </summary>
/// <remarks>
/// A person whose grant has ended, or who no longer holds the agent's product, has nothing started for them: what waits for
/// them stays, a schedule's wake is recorded as suspended, and it all goes on once they are back, which for a grant is a
/// sign-in that starts one and so asks the driver to look.
/// </remarks>
internal sealed class WorkDriver(
    LocalHarness harness, IAgentTools tools, GrantBook grants, StandingBook standings, IOptions<AssistantOptions> options, TimeProvider clock,
    ILogger<WorkDriver> logger) : BackgroundService
{
    private readonly SemaphoreSlim _asked = new(0);
    private readonly SemaphoreSlim _pass = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Background)
            return;

        void Ask(string _) => _asked.Release();
        void AskPerson(string _) => _asked.Release();
        harness.WorkChanged += Ask;
        grants.Started += AskPerson;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await PassAsync(stoppingToken);
                using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(options.Value.WorkInterval, clock, round.Token), _asked.WaitAsync(round.Token));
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
            harness.WorkChanged -= Ask;
            grants.Started -= AskPerson;
        }
    }

    /// <summary>One look at every agent's work. Internal so a test drives it.</summary>
    internal async Task PassAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken);
        try
        {
            foreach (var agent in options.Value.Agents.Where(a => tools.Serves(a.Key)).Select(a => a.Key))
            {
                try
                {
                    await PickUpAsync(agent, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not start the work of {Agent}", agent);
                }
            }
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task PickUpAsync(string agent, CancellationToken cancellationToken)
    {
        var work = await harness.WorkAsync(agent, cancellationToken);
        foreach (var queued in work.Queued)
        {
            var standing = await standings.StandingAsync(agent, queued.Subject, cancellationToken);
            if (standing != AgentStanding.Active)
            {
                if (standing != AgentStanding.Unknown)
                    await harness.SuspendWorkAsync(agent, queued.InputId, standing, cancellationToken);
                continue;
            }

            // A wake's check runs before its turn, as the person; one that says no leaves the wake to the harness.
            if (queued.Check is { } check)
            {
                var result = await tools.CallAsync(
                    new AgentCall
                    {
                        Agent = agent,
                        Subject = queued.Subject,
                        Tool = check.Tool,
                        Arguments = check.Arguments,
                        ConversationId = queued.ConversationId,
                        TurnId = "check_" + queued.InputId,
                        CallId = "check_" + Guid.NewGuid().ToString("N"),
                        Attended = false,
                        TimeZone = "UTC",
                    },
                    new NoSession(),
                    cancellationToken);

                // A check that could not run as the person leaves the wake waiting; it is not a check that failed.
                if (result.Suspended)
                {
                    await harness.SuspendWorkAsync(
                        agent, queued.InputId, result.GrantEnded ? AgentStanding.GrantEnded : AgentStanding.NotEntitled, cancellationToken);
                    continue;
                }

                var answer = await harness.CheckWorkAsync(
                    agent, queued.InputId,
                    new WorkCheckPost { Text = result.Text, IsError = result.IsError },
                    cancellationToken);
                if (answer.Value?.Wake != true)
                    continue;
            }

            var started = await harness.StartTurnAsync(
                agent,
                new TurnRequest
                {
                    MessageId = queued.MessageId,
                    ConversationId = queued.ConversationId,
                    Person = new TurnPerson { Subject = queued.Subject, DisplayName = queued.DisplayName },
                    InputId = queued.InputId,
                },
                cancellationToken);
            if (started.Refusal is { } refusal)
                logger.LogWarning(
                    "Starting the queued input of conversation {Conversation} of {Agent} was refused: {Error}",
                    queued.ConversationId, agent, refusal.Error);
        }

        foreach (var left in work.Unfinished)
        {
            if (await standings.StandingAsync(agent, left.Subject, cancellationToken) != AgentStanding.Active)
                continue;

            var started = await harness.StartTurnAsync(
                agent,
                new TurnRequest
                {
                    MessageId = $"resume:{left.ConversationId}:{left.StartedAt.ToUnixTimeMilliseconds()}",
                    ConversationId = left.ConversationId,
                    Person = new TurnPerson { Subject = left.Subject, DisplayName = left.DisplayName ?? left.Subject },
                    Resume = true,
                },
                cancellationToken);
            if (started.Refusal is { } refusal)
                logger.LogWarning(
                    "Resuming conversation {Conversation} of {Agent} was refused: {Error}", left.ConversationId, agent, refusal.Error);
        }
    }

    // A check asks nobody anything: a read tool that wants a permission is refused.
    private sealed class NoSession : IAgentCallSession
    {
        public void Progress(string text)
        {
        }

        public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken) =>
            Task.FromResult(PermissionReplies.Reject);
    }
}

/// <summary>Reads each agent's definition when the harness starts, and again when it runs out.</summary>
internal sealed class DefinitionReader(
    AgentDefinitions definitions, IOptions<AssistantOptions> options, TimeProvider clock) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        !options.Value.Background
            ? Task.CompletedTask
            : Task.WhenAll(options.Value.Agents.Where(a => !string.IsNullOrWhiteSpace(a.Value.Url)).Select(a => KeepAsync(a.Key, stoppingToken)));

    private async Task KeepAsync(string agent, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await definitions.ReadAsync(agent, cancellationToken);
                await Task.Delay(definitions.NextRead(agent), clock, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
