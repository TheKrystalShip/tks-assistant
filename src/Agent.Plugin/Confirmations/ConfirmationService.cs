using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What a confirmed action came to.</summary>
/// <param name="Status"><see cref="ConfirmationStatuses.Confirmed"/> when it did what it was asked to, <see cref="ConfirmationStatuses.Failed"/> when it did not.</param>
/// <param name="Result">What the person is told.</param>
internal sealed record ConfirmedOutcome(string Status, StagedResult Result);

/// <summary>
/// Carries out a person's decision on a staged action and says how it ended: to the person, to the
/// harness so the conversation records it, and to the surfaces following the person.
/// </summary>
/// <remarks>
/// <para>
/// <b>An action confirmed runs to its end.</b> It runs under the plugin's lifetime and not under the
/// request that carried the decision, so a person who closes the page, or a service worker the browser
/// terminates, does not leave it half done. Whoever asked sees the progress for as long as they are there.
/// </para>
/// <para>
/// <b>Telling the harness is best effort.</b> The action has run or been refused whether or not the
/// conversation hears of it, so an unreachable harness costs the history one line and is logged.
/// </para>
/// </remarks>
internal sealed class ConfirmationService(
    ConfirmationBook book,
    ProposalNotifier notifier,
    HarnessClient harness,
    PluginEventHub hub,
    IHostApplicationLifetime lifetime,
    IOptions<AssistantPluginOptions> options,
    ILogger<ConfirmationService> logger,
    IEnumerable<CardContext> cardContexts)
{
    private readonly CardSerializer _cards = new(cardContexts.Select(c => c.Context));

    /// <summary>
    /// Runs a claimed action as <paramref name="redeemer"/>: a proposal's action, or a change's undo.
    /// <paramref name="progress"/> receives each step it reports while the caller is watching.
    /// </summary>
    public async Task<ConfirmedOutcome> ConfirmAsync(
        HeldAction action, PluginPerson redeemer, bool fromNotification, Func<string, Task>? progress)
    {
        hub.Publish(action.Owner, new ProposalRunningWire { ConversationId = action.ConversationId, Handle = action.Handle });

        var run = new StagedRun(
            redeemer, action.Stager, action.ConversationId, action.Handle, fromNotification,
            async text =>
            {
                if (progress is not null)
                    await progress(text);
            },
            lifetime.ApplicationStopping, _cards);

        StagedResult result;
        try
        {
            result = await action.Execute(run);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogWarning("Shutdown interrupted a {Verb} the person confirmed", action.Verb);
            result = StagedResult.Fail(options.Value.Push.InterruptedMessage);
        }
        catch (ToolRefusal refusal)
        {
            // A refusal is the product's answer to the person, worded for them, and not a fault.
            result = StagedResult.Fail(refusal.Message);
        }
        catch (Exception ex)
        {
            // The person is told it failed and nothing more: what an exception says is the plugin's to log.
            logger.LogError(ex, "A confirmed {Verb} failed", action.Verb);
            result = StagedResult.Fail($"The {action.Verb} failed unexpectedly.");
        }

        var status = result.Success ? action.SettledByRunning : ConfirmationStatuses.Failed;
        book.Settle(action, status);
        await RecordAsync(action, status, result.Text);
        await notifier.SettledAsync(action, status, result.Text, fromNotification);
        return new ConfirmedOutcome(status, result);
    }

    /// <summary>
    /// Settles a claimed entry without running anything: a proposal declined, a change kept, an edit undone
    /// (never written). It is consumed and can never run.
    /// </summary>
    public async Task DeclineAsync(HeldAction action)
    {
        var status = action.SettledWithoutRunning;
        book.Settle(action, status);
        await RecordAsync(action, status, null);
        await notifier.SettledAsync(action, status, null, fromNotification: false);
    }

    /// <summary>Lapses an action found past its expiry; the call that lapses it records it.</summary>
    public async Task ExpireAsync(HeldAction action)
    {
        if (!book.TryExpire(action))
            return;

        await RecordAsync(action, ConfirmationStatuses.Expired, null);
        await notifier.SettledAsync(action, ConfirmationStatuses.Expired, null, fromNotification: false);
    }

    /// <summary>Lapses every waiting action past its expiry. Public so a test can drive it against a clock.</summary>
    public async Task SweepAsync()
    {
        foreach (var action in book.ExpireDue())
        {
            await RecordAsync(action, ConfirmationStatuses.Expired, null);
            await notifier.SettledAsync(action, ConfirmationStatuses.Expired, null, fromNotification: false);
        }
    }

    private async Task RecordAsync(HeldAction action, string status, string? result)
    {
        try
        {
            await harness.RecordConfirmationAsync(action.Owner, action.ConversationId, action.Handle, status, result, CancellationToken.None);
        }
        catch (HarnessException ex)
        {
            logger.LogWarning(
                "The harness was not told that the {Verb} proposal ended {Status}: {Error}", action.Verb, status, ex.Error);
        }
    }
}

/// <summary>Lapses waiting proposals on a timer.</summary>
internal sealed class ConfirmationSweeper(
    ConfirmationService confirmations, IOptions<AssistantPluginOptions> options, TimeProvider clock, ILogger<ConfirmationSweeper> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(
            options.Value.ConfirmationSweepInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(15) : options.Value.ConfirmationSweepInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await confirmations.SweepAsync();
                }
                catch (Exception ex)
                {
                    // One bad pass must not end the loop: a sweeper that stops leaves proposals unrecorded.
                    logger.LogError(ex, "Sweeping lapsed proposals failed; retrying on the next tick");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
