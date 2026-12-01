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
/// Tells a person what happens while they are away. It reads the frames of the person's event stream at the harness, which
/// <see cref="PersonWatcher"/> follows: an ask that waits, one that was answered, a turn that ended. A person is away when
/// no stream of the front's shows them the agent's chat, and has been for the presence grace; the trigger is presence.
/// </summary>
internal sealed class Away(
    AskBook asks,
    Notices notices,
    PresenceBook presence,
    ITurnOutcomes outcomes,
    IOptions<FrontOptions> options,
    TimeProvider clock)
{
    // Ends of turns nobody started that came inside the person's quiet hours, told when the hours end.
    private readonly List<(string Agent, string Subject, TurnEndedEvent Ended, DateTimeOffset After)> _held = [];

    // One pass at a time, so an ask is told once however many passes are asked for.
    private readonly SemaphoreSlim _sweeping = new(1, 1);

    /// <summary>Takes one frame of a person's event stream.</summary>
    public async Task HandleAsync(string agent, string subject, HarnessFrame frame, CancellationToken cancellationToken)
    {
        switch (frame)
        {
            case PermissionAskedFrame { TurnId: { } turnId, ConversationId: { } conversationId } asked:
                asks.Asked(agent, subject, turnId, conversationId, asked.Request, asked.NotifyAfter);
                break;

            case PermissionRepliedFrame replied:
                if (asks.Replied(replied.RequestId, replied.Reply) is { } answered)
                    await notices.SettledAsync(answered);
                break;

            case TurnEndedEvent ended:
                foreach (var lapsed in asks.Ended(ended.TurnId))
                    await notices.SettledAsync(lapsed);
                await TurnEndedAsync(agent, subject, ended, cancellationToken);
                break;
        }
    }

    /// <summary>One pass over everything waiting. Told once, to the person it waits on.</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (!notices.Active)
            return;

        await _sweeping.WaitAsync(cancellationToken);
        try
        {
            await ReleaseHeldAsync(cancellationToken);

            var push = options.Value.Push;
            var grace = TimeSpan.FromSeconds(Math.Max(push.PresenceGraceSeconds, 0));
            foreach (var waiting in asks.Unannounced(TimeSpan.FromSeconds(Math.Max(push.PollSeconds, 1))))
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                if (presence.PresentWithin(waiting.Agent, waiting.Subject, grace))
                    continue;

                if (await notices.TellAskAsync(waiting, cancellationToken))
                    asks.MarkAnnounced(waiting.Request.RequestId);
            }
        }
        finally
        {
            _sweeping.Release();
        }
    }

    // The held notices whose hours have ended are told now, the person's presence asked at that moment.
    private async Task ReleaseHeldAsync(CancellationToken cancellationToken)
    {
        List<(string Agent, string Subject, TurnEndedEvent Ended, DateTimeOffset After)> due;
        lock (_held)
        {
            var now = clock.GetUtcNow();
            due = [.. _held.Where(h => h.After <= now)];
            _held.RemoveAll(h => h.After <= now);
        }

        foreach (var (agent, subject, ended, _) in due)
            await TellAsync(agent, subject, ended, cancellationToken);
    }

    // A turn they stopped themselves, or one they watched end, tells nothing; nor does a run with nothing to tell, and one that
    // ended inside their quiet hours tells them when the hours end.
    private async Task TurnEndedAsync(string agent, string subject, TurnEndedEvent ended, CancellationToken cancellationToken)
    {
        if (!notices.Active || ended.Outcome == TurnEndOutcomes.Cancelled || ended.TurnId.Length == 0 || ended.Silent == true)
            return;

        if (ended.NotifyAfter is { } after && after > clock.GetUtcNow())
        {
            lock (_held)
                _held.Add((agent, subject, ended, after));
            return;
        }

        await TellAsync(agent, subject, ended, cancellationToken);
    }

    // Told once the person is away when it is time: a person back at the chat has seen the run.
    private async Task TellAsync(string agent, string subject, TurnEndedEvent ended, CancellationToken cancellationToken)
    {
        var grace = TimeSpan.FromSeconds(Math.Max(options.Value.Push.PresenceGraceSeconds, 0));
        if (presence.PresentWithin(agent, subject, grace))
            return;

        var outcome = await outcomes.ReadAsync(agent, subject, ended.TurnId, cancellationToken)
            ?? new TurnOutcome(null, ended.Outcome == TurnEndOutcomes.Ok ? null : "It ended without a reply");
        await notices.TellTurnEndedAsync(agent, subject, ended.ConversationId, ended.TurnId, outcome);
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
/// Answers an ask from a notification's buttons. The library has verified the handle and voided it and its sibling; the
/// person it was minted for is the one the ask waits on. The harness takes the answer as that person's.
/// </summary>
internal sealed class AskActions(AskBook asks, HarnessClient harness, ILogger<AskActions> logger) : INotificationActionHandler
{
    public const string Handled = "That has already been answered, or its turn has ended.";

    public async Task<(bool Ok, string Message)> RedeemAsync(string person, string name, string argument, CancellationToken ct)
    {
        if (asks.Find(argument) is not { Reply: null } entry || name is not (AskNotice.OnceButton or AskNotice.RejectButton))
            return (false, Handled);

        if (name == AskNotice.OnceButton && !entry.Request.Notification)
            return (false, "This cannot be allowed from a notification; open the assistant to answer it there.");

        if (!string.Equals(entry.Subject, person, StringComparison.Ordinal) || !asks.Answering(argument, person, fromNotification: true))
            return (false, Handled);

        try
        {
            await harness.ReplyPermissionAsync(
                entry.Agent, entry.Subject, entry.TurnId, argument, new PermissionReplyPost { Reply = name }, ct);
        }
        catch (HarnessException ex)
        {
            logger.LogInformation("A notification's answer to an ask was not taken: {Error}", ex.Error);
            return (false, Handled);
        }

        asks.Answered(argument, name);
        return name == AskNotice.OnceButton ? (true, "Allowed — the assistant goes on now.") : (true, "Rejected.");
    }
}
