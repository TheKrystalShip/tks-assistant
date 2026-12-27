using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Assistant.Front.Push;

/// <summary>Reads how a turn that has ended came out.</summary>
internal interface ITurnOutcomes
{
    /// <summary>The turn's reply or failure, or null when the harness no longer holds it.</summary>
    Task<TurnOutcome?> ReadAsync(string agent, string subject, string turnId, CancellationToken cancellationToken);
}

/// <summary>A finished turn's outcome, read from the turn's own stream at the harness.</summary>
internal sealed class HarnessTurnOutcomes(HarnessClient harness) : ITurnOutcomes
{
    public async Task<TurnOutcome?> ReadAsync(string agent, string subject, string turnId, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await harness.FollowTurnAsync(agent, subject, turnId, 0, cancellationToken);
            await foreach (var frame in stream.ReadAsync(cancellationToken))
            {
                if (frame is TurnFinalFrame final)
                    return new TurnOutcome(final.Text, null);
                if (frame is TurnErrorFrame error)
                    return new TurnOutcome(null, error.Message);
            }
        }
        catch (HarnessException)
        {
        }

        return null;
    }
}

/// <summary>
/// Tells a person what the harness owes them while they are away (decision 0148). The harness keeps a notice for each ask
/// that waits on a person and each run that ended with something to say; this reads the notices that are due, tells the person
/// by push when they are away, and records each told. It keeps no notice of its own: it reads what is due when it starts to
/// follow a person and whenever their event stream says a notice became due, and on a timer for what it could not tell or
/// record. A person is away when no stream of the front's shows them the agent's chat, and has been for the presence grace;
/// the trigger is presence at the moment a notice is due. A person present then saw it: it is recorded told without a push,
/// and is never pushed later. Delivery is at least once: a notice pushed but not recorded is pushed again.
/// </summary>
internal sealed class Away(
    HarnessClient harness,
    Notices notices,
    PresenceBook presence,
    ITurnOutcomes outcomes,
    IOptions<FrontOptions> options,
    ILogger<Away> logger)
{
    // The people with a notice due that could not be told or recorded, which the timer looks at again.
    private readonly HashSet<(string Agent, string Subject)> _waiting = [];

    // One pass at a time, so a notice is told once however many passes are asked for.
    private readonly SemaphoreSlim _telling = new(1, 1);

    /// <summary>The front follows the person's event stream, from the start or again: what is due is told.</summary>
    public Task FollowingAsync(string agent, string subject, CancellationToken cancellationToken) =>
        TellDueAsync(agent, subject, cancellationToken);

    /// <summary>Takes one frame of a person's event stream.</summary>
    public async Task HandleAsync(string agent, string subject, HarnessFrame frame, CancellationToken cancellationToken)
    {
        switch (frame)
        {
            // What became due is read; so is what is due when the harness began a log anew, since a frame may have been lost.
            case NoticeDueEvent or LogGapFrame:
                await TellDueAsync(agent, subject, cancellationToken);
                break;

            case PermissionRepliedFrame replied when notices.Active:
                await notices.SettledAsync(subject, replied);
                break;

            // What was told of a conversation goes with it.
            case ConversationDeletedEvent deleted:
                notices.Forget(agent, subject, deleted.ConversationId);
                break;
        }
    }

    /// <summary>One pass over the people who have a notice due that was not told.</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        (string Agent, string Subject)[] people;
        lock (_waiting)
            people = [.. _waiting];

        foreach (var (agent, subject) in people)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            await TellDueAsync(agent, subject, cancellationToken);
        }
    }

    // Reads the person's due notices and tells those whose person is away.
    private async Task TellDueAsync(string agent, string subject, CancellationToken cancellationToken)
    {
        if (!notices.Active)
            return;

        await _telling.WaitAsync(cancellationToken);
        try
        {
            var left = false;
            try
            {
                var push = options.Value.Push;
                var grace = TimeSpan.FromSeconds(Math.Max(push.PresenceGraceSeconds, 0));
                foreach (var notice in (await harness.NoticesAsync(agent, subject, cancellationToken)).Notices)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        left = true;
                        break;
                    }

                    // A person at the chat when it is due sees it there: it is recorded told, and never pushed later.
                    var present = presence.PresentWithin(agent, subject, grace);

                    // A kind this front does not know is left to a deliverer that does.
                    bool? told = notice.Kind switch
                    {
                        NoticeKinds.Ask or NoticeKinds.TurnEnded when present => true,
                        NoticeKinds.Ask => await notices.TellAskAsync(notice, cancellationToken),
                        NoticeKinds.TurnEnded => await TellEndedAsync(notice, cancellationToken),
                        // A reminder is for the evening before, wherever the person is, so it is told present or not.
                        NoticeKinds.Reminder => await notices.TellReminderAsync(notice, cancellationToken),
                        _ => null,
                    };
                    if (told is null)
                        continue;
                    if (told == true)
                        await harness.NoticeToldAsync(agent, subject, notice.Id, cancellationToken);
                    else
                        left = true;
                }
            }
            catch (HarnessException ex)
            {
                // What the harness could not say is asked again: nothing owed is lost by its being down.
                logger.LogDebug("The notices of {Subject} under {Agent} could not be read or recorded: {Error}", subject, agent, ex.Error);
                left = true;
            }

            lock (_waiting)
            {
                if (left)
                    _waiting.Add((agent, subject));
                else
                    _waiting.Remove((agent, subject));
            }
        }
        finally
        {
            _telling.Release();
        }
    }

    private async Task<bool> TellEndedAsync(Notice notice, CancellationToken cancellationToken)
    {
        var outcome = await outcomes.ReadAsync(notice.Agent, notice.Subject, notice.TurnId, cancellationToken)
            ?? new TurnOutcome(null, notice.Outcome == TurnEndOutcomes.Ok ? null : "It ended without a reply");
        return await notices.TellTurnEndedAsync(notice.Agent, notice.Subject, notice.ConversationId, notice.TurnId, outcome);
    }
}

/// <summary>Sweeps waiting asks, and the notices held for quiet hours, on a timer.</summary>
internal sealed class AskPushWorker(Away away, Notices notices, IOptions<FrontOptions> options, TimeProvider clock, ILogger<AskPushWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!notices.Active)
        {
            logger.LogInformation("Notifications are off; waiting asks are recorded nowhere.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(options.Value.Push.PollSeconds, 1)), clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    return;
                await away.SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // One bad pass must not end the loop: a worker that stops means silence from here on.
                logger.LogError(ex, "Ask notification pass failed; retrying on the next tick");
            }
        }
    }
}

/// <summary>
/// Answers a notification's buttons. The library has verified the handle and voided it and its sibling; the person it was
/// minted for is the one it was told to. An ask's buttons name the agent, turn and ask, and the harness takes the answer as that
/// person's, refusing one for an ask that is not theirs or was answered. A reminder's Done with it names the agent and the
/// entry, and the harness ends the entry today.
/// </summary>
internal sealed class NoticeActions(HarnessClient harness, ILogger<NoticeActions> logger) : INotificationActionHandler
{
    public const string Handled = "That has already been answered, or its turn has ended.";

    public const string Gone = "That entry is no longer in your memory.";

    public async Task<(bool Ok, string Message)> RedeemAsync(string person, string name, string argument, CancellationToken ct)
    {
        if (name == ReminderNotice.EndButton)
            return await EndAsync(person, argument, ct);

        if (AskNotice.ParseArgument(argument) is not var (agent, turnId, requestId)
            || name is not (AskNotice.OnceButton or AskNotice.RejectButton))
            return (false, Handled);

        try
        {
            await harness.ReplyPermissionAsync(
                agent, person, turnId, requestId, new PermissionReplyPost { Reply = name, Source = AnswerSources.Notification }, ct);
        }
        catch (HarnessException ex)
        {
            logger.LogInformation("A notification's answer to an ask was not taken: {Error}", ex.Error);
            return (false, Handled);
        }

        return name == AskNotice.OnceButton ? (true, "Allowed — the assistant goes on now.") : (true, "Rejected.");
    }

    private async Task<(bool Ok, string Message)> EndAsync(string person, string argument, CancellationToken ct)
    {
        if (ReminderNotice.ParseArgument(argument) is not var (agent, key))
            return (false, Gone);
        try
        {
            await harness.EndMemoryAsync(agent, person, key, ct);
        }
        catch (HarnessException ex)
        {
            logger.LogInformation("A reminder's Done with it was not taken: {Error}", ex.Error);
            return (false, Gone);
        }

        return (true, "Done. It is kept, marked as over.");
    }
}
