using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What an undo came to.</summary>
/// <param name="Status"><see cref="ConfirmationStatuses.Undone"/> when it reversed the change, <see cref="ConfirmationStatuses.Failed"/> when it did not.</param>
/// <param name="Result">What the person is told.</param>
internal sealed record ConfirmedOutcome(string Status, ChangeResult Result);

/// <summary>
/// Carries out a person's decision on a change and says how it ended: to the person, to the harness so the
/// conversation records it, and to the surfaces following the person.
/// </summary>
/// <remarks>
/// <para>
/// <b>An undo runs to its end.</b> It runs under the plugin's lifetime and not under the request that carried
/// the decision, so a person who closes the page does not leave it half done. Whoever asked sees the progress
/// for as long as they are there.
/// </para>
/// <para>
/// <b>Telling the harness is best effort.</b> The change has been reversed or kept whether or not the
/// conversation hears of it, so an unreachable harness costs the history one line and is logged.
/// </para>
/// </remarks>
internal sealed class ConfirmationService(
    ConfirmationBook book,
    HarnessClient harness,
    PluginEventHub hub,
    IHostApplicationLifetime lifetime,
    ILogger<ConfirmationService> logger,
    IEnumerable<CardContext> cardContexts)
{
    private readonly CardSerializer _cards = new(cardContexts.Select(c => c.Context));

    /// <summary>
    /// Undoes a claimed change as <paramref name="redeemer"/>. <paramref name="progress"/> receives each step it
    /// reports while the caller is watching.
    /// </summary>
    public async Task<ConfirmedOutcome> UndoAsync(HeldAction action, PluginPerson redeemer, Func<string, Task>? progress)
    {
        hub.Publish(action.Owner, new ConfirmationRunningFrame { ConversationId = action.ConversationId, Handle = action.Handle });

        var run = new ChangeRun(
            redeemer, action.Stager, action.ConversationId, action.Handle, fromNotification: false,
            async text =>
            {
                if (progress is not null)
                    await progress(text);
            },
            lifetime.ApplicationStopping, _cards);

        ChangeResult result;
        try
        {
            result = await action.Execute(run);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            logger.LogWarning("Shutdown interrupted undoing a {Verb}", action.Verb);
            result = ChangeResult.Fail("The assistant restarted while this was being undone; check on it before trying again.");
        }
        catch (ToolRefusal refusal)
        {
            // A refusal is the product's answer to the person, worded for them, and not a fault.
            result = ChangeResult.Fail(refusal.Message);
        }
        catch (Exception ex)
        {
            // The person is told it failed and nothing more: what an exception says is the plugin's to log.
            logger.LogError(ex, "Undoing a {Verb} failed", action.Verb);
            result = ChangeResult.Fail($"Undoing the {action.Verb} failed unexpectedly.");
        }

        var status = result.Success ? ConfirmationStatuses.Undone : ConfirmationStatuses.Failed;
        book.Settle(action, status);
        await RecordAsync(action, status, result.Text);
        return new ConfirmedOutcome(status, result);
    }

    /// <summary>Keeps a claimed change: it is consumed and can no longer be undone.</summary>
    public async Task KeepAsync(HeldAction action)
    {
        book.Settle(action, ConfirmationStatuses.Kept);
        await RecordAsync(action, ConfirmationStatuses.Kept, null);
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
                "The harness was not told that the {Verb} change ended {Status}: {Error}", action.Verb, status, ex.Error);
        }
    }
}
