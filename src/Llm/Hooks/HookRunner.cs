using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>What the hooks made of a call that does not run.</summary>
/// <param name="Text">What the model reads as its result.</param>
/// <param name="Held">Whether it was held back once, rather than refused.</param>
/// <param name="Run">What stopped it, as it is recorded; null on a call not run because a hook broke.</param>
internal sealed record StoppedCall(string Text, bool Held, HookRun? Run = null);

/// <summary>What the hooks made of a reply: what is appended to it, and the verdict that sends the turn back, if one does.</summary>
internal sealed record EndOutcome(string? Amendment, EndVerdict? SendBack, HookRun? Run);

/// <summary>
/// Runs one turn's hooks at each point, in the order given, and keeps what they answered. The first that stops a call or
/// sends the turn back ends the round of hooks; notes add up.
/// </summary>
internal sealed class HookRunner(IReadOnlyList<ITurnHook> hooks, TimeProvider clock, ILogger logger)
{
    /// <summary>The most times one turn is sent back, by all of its hooks but those that count alone.</summary>
    internal const int MaxSendBacks = 4;

    private readonly ConcurrentDictionary<(ITurnHook Hook, string Tool), int> _heldIn = new();
    private readonly Dictionary<ITurnHook, int> _sentBack = [];
    private readonly ConcurrentQueue<HookRun> _runs = new();
    private HookFault? _fault;
    private int _sendBacks;

    /// <summary>What the hooks answered, in order; a run that had nothing to say is not in it.</summary>
    public IReadOnlyList<HookRun> Runs => [.. _runs];

    /// <summary>The first hook that broke; null while none has.</summary>
    public HookFault? Fault => Volatile.Read(ref _fault);

    /// <summary>Asks the hooks about a call of round <paramref name="round"/>; null when it runs. Once a hook has broken, no call runs.</summary>
    public async Task<StoppedCall?> BeforeCallAsync(HookCall call, int round, CancellationToken cancellationToken)
    {
        var tool = call.Call.Name.Name;
        foreach (var hook in hooks)
        {
            if (!hook.Sees(HookPoint.BeforeCall, tool))
                continue;
            var started = clock.GetTimestamp();
            var (verdict, broke) = await RunAsync(hook, HookPoint.BeforeCall, call.Call, ct => hook.BeforeCallAsync(call, ct), cancellationToken);
            if (broke)
                return new StoppedCall(HookText.NotRun, Held: false);
            if (verdict is null)
                continue;

            if (verdict.Refuses)
            {
                return new StoppedCall(HookText.Of(tool, verdict), Held: false, Keep(hook, HookPoint.BeforeCall, HookAnswers.Refused, call.Call, started));
            }

            // Held once: a call of a later round was made with the note read. The calls of the round it was held in were not.
            if (_heldIn.GetOrAdd((hook, tool), round) < round)
                continue;
            return new StoppedCall(HookText.Of(tool, verdict), Held: true, Keep(hook, HookPoint.BeforeCall, HookAnswers.Held, call.Call, started));
        }

        return null;
    }

    /// <summary>What the hooks add under a call's result, framed; null when nothing.</summary>
    public async Task<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken)
    {
        List<string>? notes = null;
        foreach (var hook in hooks)
        {
            if (!hook.Sees(HookPoint.AfterCall, call.Call.Name.Name))
                continue;
            var started = clock.GetTimestamp();
            var (note, broke) = await RunAsync(hook, HookPoint.AfterCall, call.Call, ct => hook.AfterCallAsync(call, result, ct), cancellationToken);
            if (broke)
                break;
            if (string.IsNullOrWhiteSpace(note))
                continue;
            Keep(hook, HookPoint.AfterCall, HookAnswers.Noted, call.Call, started);
            (notes ??= []).Add(HookText.Note(note));
        }

        return notes is null ? null : string.Join("\n", notes);
    }

    /// <summary>Asks the hooks about a reply. A hook past its own limit, or the turn's, sends nothing back.</summary>
    public async Task<EndOutcome> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken)
    {
        string? amended = null;
        foreach (var hook in hooks)
        {
            if (!hook.Sees(HookPoint.BeforeEnd, null))
                continue;
            var started = clock.GetTimestamp();
            var asked = amended is null ? reply : reply with { Text = reply.Text + amended };
            var (verdict, broke) = await RunAsync(hook, HookPoint.BeforeEnd, null, ct => hook.BeforeEndAsync(asked, ct), cancellationToken);
            if (broke)
                break;
            if (verdict is null)
                continue;

            if (verdict.WantsRound && !reply.Closing)
            {
                // Past the last send-back the reply stands as written: what the verdict carries is a notice of an attempt
                // that will not come.
                var spent = _sentBack.GetValueOrDefault(hook);
                if (spent >= hook.MaxSendBacks || !hook.CountsAlone && _sendBacks >= MaxSendBacks)
                    continue;
                _sentBack[hook] = spent + 1;
                if (!hook.CountsAlone)
                    _sendBacks++;
                var run = KeepEnd(hook, verdict, verdict.TakesBack ? HookAnswers.TakenBack : HookAnswers.Continued, reply, started);
                return new EndOutcome(Join(amended, verdict.Amendment), verdict, run);
            }

            if (string.IsNullOrEmpty(verdict.Amendment))
                continue;
            amended = Join(amended, verdict.Amendment);
            KeepEnd(hook, verdict, HookAnswers.Amended, reply, started);
        }

        return new EndOutcome(amended, null, null);
    }

    private static string? Join(string? first, string? second) =>
        string.IsNullOrEmpty(first) ? (string.IsNullOrEmpty(second) ? null : second) : first + second;

    private HookRun KeepEnd(ITurnHook hook, EndVerdict verdict, string answer, HookReply reply, long started) =>
        Keep(verdict.Check?.Name ?? hook.Name, verdict.Check?.Title ?? hook.Title, HookPoint.BeforeEnd, answer, null, started, after: reply.Calls.Count);

    private HookRun Keep(ITurnHook hook, HookPoint point, string answer, LlmToolCall? call, long started) =>
        Keep(hook.Name, hook.Title, point, answer, call, started);

    private HookRun Keep(
        string name, string title, HookPoint point, string answer, LlmToolCall? call, long started, string? reason = null, int? after = null)
    {
        var run = new HookRun(
            name, title, HookPoints.NameOf(point), answer, call?.Name.Name, call?.Id,
            (long)clock.GetElapsedTime(started).TotalMilliseconds, clock.GetUtcNow(), reason, after);
        _runs.Enqueue(run);
        return run;
    }

    // One run of one hook. A hook that ignores its token is left behind when its time is up.
    private async Task<(T? Answer, bool Broke)> RunAsync<T>(
        ITurnHook hook, HookPoint point, LlmToolCall? call, Func<CancellationToken, ValueTask<T?>> run, CancellationToken cancellationToken)
        where T : class
    {
        var started = clock.GetTimestamp();
        string reason;
        var (name, title) = (hook.Name, hook.Title);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var answer = run(limit.Token);
            if (answer.IsCompletedSuccessfully)
                return (answer.Result, false);
            return (await answer.AsTask().WaitAsync(hook.Timeout, clock, cancellationToken), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The wait can end before the turn's token reaches the hook's own, and leaving here unlinks the two: the hook is
            // told itself, or it would run on.
            await limit.CancelAsync();
            throw;
        }
        catch (TimeoutException)
        {
            reason = HookText.TooLong(hook.Timeout);
            logger.LogError("Hook {Hook} did not answer within {Seconds} s at {Point} {Tool}", hook.Name, hook.Timeout.TotalSeconds, point, call?.Name.Name);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            if (ex is HookBrokeException named)
                (name, title) = (named.Hook, named.Title);
            logger.LogError(ex, "Hook {Hook} broke at {Point} {Tool}", name, point, call?.Name.Name);
        }

        await limit.CancelAsync();
        Interlocked.CompareExchange(ref _fault, new HookFault(name, title, point, reason, call?.Name.Name), null);
        Keep(name, title, point, HookAnswers.Broke, call, started, reason);
        return (null, true);
    }
}
