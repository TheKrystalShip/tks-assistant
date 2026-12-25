using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Starts the work an agent's conversations hold, itself, as the person: a queued message whose turn is due, a
/// monitor's wake, and a turn the harness left unfinished. It looks when asked to, when the model is back after it lent the
/// graphics card, when sub-agents' reports have waited for the others as long as they may, and every
/// <see cref="AssistantOptions.WorkInterval"/>.
/// </summary>
/// <remarks>
/// A person the agent's header source refuses with a lasting refusal has nothing started for them: what waits for them
/// stays, and it all goes on once the source says their access is back, which
/// asks the driver to look.
/// </remarks>
internal sealed class WorkDriver(
    LocalHarness harness, IAgentTools tools, AgentHeaders headers, IOptions<AssistantOptions> options, TimeProvider clock,
    ILogger<WorkDriver> logger, IBackendPresence presence) : BackgroundService
{
    private readonly SemaphoreSlim _asked = new(0);
    private readonly SemaphoreSlim _pass = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Background)
            return;

        void Ask(string _) => _asked.Release();
        void AskPerson(string _) => _asked.Release();
        void AskBack() => _asked.Release();
        harness.WorkChanged += Ask;
        harness.RecoverCommands();
        headers.Resumed += AskPerson;
        presence.Returned += AskBack;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Read before the pass, so a wait that ends while it runs has the next one follow at once.
                var due = await NextAsync(stoppingToken);
                await PassAsync(stoppingToken);
                var wait = options.Value.WorkInterval;
                if (due is { } at && at - clock.GetUtcNow() is var left && left < wait)
                    wait = left > TimeSpan.Zero ? left : TimeSpan.Zero;
                using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(Task.Delay(wait, clock, round.Token), _asked.WaitAsync(round.Token));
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
            headers.Resumed -= AskPerson;
            presence.Returned -= AskBack;
        }
    }

    // When work falls due by time alone; null when none does, or when it cannot be read, and the interval is the next look.
    private async Task<DateTimeOffset?> NextAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await harness.NextWorkAsync(null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read when the next work falls due");
            return null;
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
            // A person who cannot be acted for now: what waits for them stays in the inbox until they are back.
            if ((await headers.AccessAsync(agent, queued.Subject, cancellationToken)).State != AgentAccessState.Active)
                continue;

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
            // A wake with nothing left to tell is gone, and one that waits for the model is still in the inbox.
            if (started.Refusal is { Error: not (HarnessErrors.NothingToTell or HarnessErrors.ModelAway) } refusal)
                logger.LogWarning(
                    "Starting the queued input of conversation {Conversation} of {Agent} was refused: {Error}",
                    queued.ConversationId, agent, refusal.Error);
        }

        foreach (var left in work.Unfinished)
        {
            if ((await headers.AccessAsync(agent, left.Subject, cancellationToken)).State != AgentAccessState.Active)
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
            : Task.WhenAll(options.Value.Agents.Where(a => a.Value.HasServer).Select(a => KeepAsync(a.Key, stoppingToken)));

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
