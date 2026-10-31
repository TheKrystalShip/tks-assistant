using System.Security.Cryptography;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Where a staged action stands.</summary>
internal enum HeldState
{
    /// <summary>Waiting for its person to decide.</summary>
    Waiting,

    /// <summary>Taken by a decision that is carrying it out.</summary>
    Running,

    /// <summary>Over: it ran, was declined, or lapsed. The entry is kept so a late press is understood.</summary>
    Settled,
}

/// <summary>An action a tool staged, with everything needed to run it when its person confirms.</summary>
internal sealed class HeldAction
{
    public required string Handle { get; init; }

    /// <summary>
    /// <see cref="ConfirmationKinds.Proposal"/>, an action that runs once confirmed;
    /// <see cref="ConfirmationKinds.Change"/>, an action already taken whose reversal <see cref="Execute"/> is;
    /// or <see cref="ConfirmationKinds.Edit"/>, an edit not yet written, which <see cref="Execute"/> writes.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>Whether the person keeps or undoes this rather than confirming it.</summary>
    public bool IsChange => ConfirmationKinds.IsKeepable(Kind);

    /// <summary>Whether this is an edit, written only when the person keeps it.</summary>
    public bool IsEdit => Kind == ConfirmationKinds.Edit;

    /// <summary>
    /// Whether <paramref name="decision"/> runs <see cref="Execute"/>: confirming a proposal, undoing a change,
    /// keeping an edit. The other decision of each kind settles it without running anything.
    /// </summary>
    public bool Runs(string decision) => Kind switch
    {
        ConfirmationKinds.Change => decision == "undo",
        ConfirmationKinds.Edit => decision == "keep",
        _ => decision == "confirm",
    };

    /// <summary>The status a decision that runs nothing ends it with.</summary>
    public string SettledWithoutRunning => Kind switch
    {
        ConfirmationKinds.Change => ConfirmationStatuses.Kept,
        ConfirmationKinds.Edit => ConfirmationStatuses.Undone,
        _ => ConfirmationStatuses.Declined,
    };

    /// <summary>The status running <see cref="Execute"/> successfully ends it with.</summary>
    public string SettledByRunning => Kind switch
    {
        ConfirmationKinds.Change => ConfirmationStatuses.Undone,
        ConfirmationKinds.Edit => ConfirmationStatuses.Kept,
        _ => ConfirmationStatuses.Confirmed,
    };

    /// <summary>The tool whose call made it; it writes an edit or reverses a change.</summary>
    public string? Tool { get; init; }

    /// <summary>What a change or edit edited, already fitted to the wire; null otherwise.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; init; }

    /// <summary>The tool's payload for writing an edit or reversing a change; kept by the harness with the conversation.</summary>
    public System.Text.Json.JsonElement? Payload { get; init; }

    /// <summary>The subject of the person it was staged for: the only one who may redeem it.</summary>
    public required string Owner { get; init; }

    /// <summary>The person as they were when the action was staged.</summary>
    public required PluginPerson Stager { get; init; }

    public required string ConversationId { get; init; }

    public required string Verb { get; init; }

    public required string Subject { get; init; }

    public required string Target { get; init; }

    public required string Summary { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required Func<StagedRun, Task<StagedResult>> Execute { get; init; }

    /// <summary>Whether a notification's button may confirm it, which presents no session.</summary>
    public required bool RunsFromNotification { get; init; }

    // The fields below change under the book's lock.

    /// <summary>Where it stands in the order the book took its entries; what lists them oldest first.</summary>
    public long Order { get; set; }

    /// <summary>Whether the harness took the descriptor; an action it did not is never shown, so never announced.</summary>
    public bool Proposed { get; set; }

    /// <summary>Whether a notification went out for it.</summary>
    public bool Announced { get; set; }

    public HeldState State { get; set; } = HeldState.Waiting;

    /// <summary>One of <see cref="ConfirmationStatuses"/> once settled.</summary>
    public string? Status { get; set; }

    public DateTimeOffset? SettledAt { get; set; }

    public PendingConfirmation Describe() => new()
    {
        Handle = Handle,
        Kind = Kind,
        Edits = Edits,
        Payload = Payload,
        Verb = Verb,
        Subject = Subject,
        Target = Target,
        Summary = Summary,
        ExpiresAt = ExpiresAt,
    };
}

/// <summary>What asking for an action by its handle came to.</summary>
internal enum ClaimOutcome
{
    /// <summary>The action is the caller's to run or discard, and is now taken.</summary>
    Claimed,

    /// <summary>No such handle, or one past the retention window.</summary>
    Unknown,

    /// <summary>The handle belongs to somebody else. It is left standing: a wrong guess must not cancel an action its owner is about to approve.</summary>
    NotYours,

    /// <summary>Already decided, by a press that got there first.</summary>
    Handled,

    /// <summary>Past its expiry with nobody deciding.</summary>
    Expired,
}

/// <summary>
/// The actions staged tools are holding for their people, in memory and redeemed once by their handle.
/// </summary>
/// <remarks>
/// <para>
/// <b>The handle is the capability.</b> What would be done stays here and a surface holds only the
/// handle, so it is minted from a cryptographic source and carries nothing about what it redeems:
/// 16 random bytes in 32 hex characters, which fits every surface's identifier limit.
/// </para>
/// <para>
/// <b>Redemption is single-use.</b> An action approved twice (a double-pressed button, a button and a
/// notification arriving together) would be a second execution of something asked for once, so whichever
/// press arrives first takes it and the others are told it was handled.
/// </para>
/// <para>
/// <b>Held in memory.</b> A proposal is minutes old; one that outlived a restart would be a button
/// carrying out a decision nobody remembers.
/// </para>
/// </remarks>
internal sealed class ConfirmationBook(TimeProvider clock, IOptions<AssistantPluginOptions> options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HeldAction> _held = new(StringComparer.Ordinal);
    private long _order;

    /// <summary>How many actions the book holds, settled ones included.</summary>
    public int Count
    {
        get { lock (_gate) return _held.Count; }
    }

    /// <summary>The wall clock the book reads.</summary>
    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>Holds a new action under a fresh handle and describes it. It is not announced until <see cref="MarkProposed"/>.</summary>
    public PendingConfirmation Hold(
        PluginPerson stager, string conversationId, string verb, string subject, string target, string summary,
        Func<StagedRun, Task<StagedResult>> execute, TimeSpan? lifetime, bool runsFromNotification,
        string kind = ConfirmationKinds.Proposal, IReadOnlyList<ChangeEdit>? edits = null,
        string? tool = null, System.Text.Json.JsonElement? payload = null)
    {
        var action = new HeldAction
        {
            Handle = NewHandle(),
            Kind = kind,
            Tool = tool,
            Payload = payload,
            Edits = edits is { Count: > 0 } ? [.. edits.Select(ChangeEdits.Fit)] : null,
            Owner = stager.Subject,
            Stager = stager,
            ConversationId = conversationId,
            Verb = verb,
            Subject = subject,
            Target = target,
            Summary = summary,
            // A change or edit waits for the person however long they take.
            ExpiresAt = ConfirmationKinds.IsKeepable(kind)
                ? DateTimeOffset.MaxValue
                : clock.GetUtcNow() + (lifetime ?? options.Value.ConfirmationLifetime),
            Execute = execute,
            RunsFromNotification = runsFromNotification,
        };

        lock (_gate)
        {
            Prune();
            action.Order = ++_order;
            _held.Add(action.Handle, action);
        }

        return action.Describe();
    }

    /// <summary>
    /// Holds again a change or edit the harness keeps and this book does not (the plugin restarted since it was
    /// made), with <paramref name="execute"/> bound to its tool, and returns the entry. One the book holds is
    /// returned as it is.
    /// </summary>
    public HeldAction Restore(
        PluginPerson owner, string conversationId, string tool, PendingConfirmation held,
        Func<StagedRun, Task<StagedResult>> execute)
    {
        lock (_gate)
        {
            if (_held.TryGetValue(held.Handle, out var known))
                return known;

            var action = new HeldAction
            {
                Handle = held.Handle,
                Kind = held.Kind ?? ConfirmationKinds.Proposal,
                Tool = tool,
                Payload = held.Payload,
                Edits = held.Edits,
                Owner = owner.Subject,
                Stager = owner,
                ConversationId = conversationId,
                Verb = held.Verb,
                Subject = held.Subject,
                Target = held.Target,
                Summary = held.Summary,
                ExpiresAt = DateTimeOffset.MaxValue,
                Execute = execute,
                RunsFromNotification = false,
                Proposed = true,
                Order = ++_order,
            };
            _held.Add(action.Handle, action);
            return action;
        }
    }

    /// <summary>The changes and edits of <paramref name="owner"/>'s conversation this book holds and nobody decided, oldest first.</summary>
    public IReadOnlyList<HeldAction> Undecided(string owner, string conversationId)
    {
        lock (_gate)
            return [.. _held.Values
                .Where(a => a.IsChange && a.State == HeldState.Waiting && a.Owner == owner && a.ConversationId == conversationId)
                .OrderBy(a => a.Order)];
    }

    /// <summary>The action under <paramref name="handle"/>, without taking it; null when the book has none.</summary>
    public HeldAction? Peek(string handle)
    {
        lock (_gate)
            return _held.GetValueOrDefault(handle);
    }

    /// <summary>The actions still waiting on a decision, oldest first.</summary>
    public IReadOnlyList<HeldAction> Waiting()
    {
        lock (_gate)
            return [.. _held.Values.Where(a => a.State == HeldState.Waiting).OrderBy(a => a.ExpiresAt)];
    }

    /// <summary>The harness took the descriptor: the person is being shown the proposal.</summary>
    public void MarkProposed(string handle)
    {
        lock (_gate)
        {
            if (_held.TryGetValue(handle, out var action))
                action.Proposed = true;
        }
    }

    /// <summary>The harness did not take the descriptor: nobody was shown the proposal, so nothing is left to redeem.</summary>
    public void Discard(string handle)
    {
        lock (_gate)
            _held.Remove(handle);
    }

    /// <summary>
    /// Takes the action for <paramref name="subject"/>. Taking is what makes redemption single-use; a
    /// handle of somebody else's, an unknown one and one already handled are all left as they were.
    /// </summary>
    public ClaimOutcome Claim(string? handle, string subject, out HeldAction? action)
    {
        action = null;
        lock (_gate)
        {
            if (handle is null || !_held.TryGetValue(handle, out var held))
                return ClaimOutcome.Unknown;

            action = held;
            if (!string.Equals(held.Owner, subject, StringComparison.Ordinal))
            {
                action = null;
                return ClaimOutcome.NotYours;
            }

            if (held.State == HeldState.Settled && held.Status == ConfirmationStatuses.Expired)
                return ClaimOutcome.Expired;
            if (held.State != HeldState.Waiting)
                return ClaimOutcome.Handled;
            if (held.ExpiresAt <= clock.GetUtcNow())
                return ClaimOutcome.Expired;

            held.State = HeldState.Running;
            return ClaimOutcome.Claimed;
        }
    }

    /// <summary>Ends a claimed action with <paramref name="status"/>.</summary>
    public void Settle(HeldAction action, string status)
    {
        lock (_gate)
        {
            action.State = HeldState.Settled;
            action.Status = status;
            action.SettledAt = clock.GetUtcNow();
        }
    }

    /// <summary>Lapses a waiting action past its expiry. True only for the call that did it, which is the one that records it.</summary>
    public bool TryExpire(HeldAction action)
    {
        lock (_gate)
        {
            if (action.State != HeldState.Waiting || action.ExpiresAt > clock.GetUtcNow())
                return false;

            action.State = HeldState.Settled;
            action.Status = ConfirmationStatuses.Expired;
            action.SettledAt = clock.GetUtcNow();
            return true;
        }
    }

    /// <summary>
    /// Lapses every waiting action past its expiry and returns the ones the person was shown, which are
    /// the ones whose ending is recorded. One no one was shown (its tool failed after staging it) lapses silently.
    /// </summary>
    public IReadOnlyList<HeldAction> ExpireDue()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var due = _held.Values.Where(a => a.State == HeldState.Waiting && a.ExpiresAt <= now).ToList();
            foreach (var action in due)
            {
                action.State = HeldState.Settled;
                action.Status = ConfirmationStatuses.Expired;
                action.SettledAt = now;
            }

            return [.. due.Where(a => a.Proposed)];
        }
    }

    /// <summary>Waiting actions the person was shown and no notification went out for. Lapsed ones are excluded: their buttons would be dead before they were drawn.</summary>
    public IReadOnlyList<HeldAction> Unannounced()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            // A change waits on nobody: it is already done, so no notification asks about it.
            return [.. _held.Values.Where(a => a.State == HeldState.Waiting && a.Proposed && !a.Announced && !a.IsChange && a.ExpiresAt > now)];
        }
    }

    public void MarkAnnounced(string handle)
    {
        lock (_gate)
        {
            if (_held.TryGetValue(handle, out var action))
                action.Announced = true;
        }
    }

    // Settled entries stay for the retention window; a lapsed one nobody touched is settled by the sweep first.
    private void Prune()
    {
        var cutoff = clock.GetUtcNow() - options.Value.ConfirmationRetention;
        foreach (var handle in _held.Where(h => h.Value.SettledAt is { } at && at < cutoff).Select(h => h.Key).ToList())
            _held.Remove(handle);
    }

    private static string NewHandle()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}
