using System.Security.Cryptography;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Where a change stands.</summary>
internal enum HeldState
{
    /// <summary>Waiting for its person to decide.</summary>
    Waiting,

    /// <summary>Taken by an undo that is carrying it out.</summary>
    Running,

    /// <summary>Over: kept or undone. The entry is kept so a late press is understood.</summary>
    Settled,
}

/// <summary>A change a tool made, with everything needed to undo it when its person asks.</summary>
internal sealed class HeldAction
{
    public required string Handle { get; init; }

    /// <summary>The tool whose call made it, which reverses it.</summary>
    public string? Tool { get; init; }

    /// <summary>What the change edited, already fitted to the wire; null otherwise.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; init; }

    /// <summary>The tool's payload for reversing it; kept by the harness with the conversation.</summary>
    public System.Text.Json.JsonElement? Payload { get; init; }

    /// <summary>The subject of the person it was made for: the only one who may undo it.</summary>
    public required string Owner { get; init; }

    /// <summary>The person as they were when the change was made.</summary>
    public required PluginPerson Stager { get; init; }

    public required string ConversationId { get; init; }

    public required string Verb { get; init; }

    public required string Subject { get; init; }

    public required string Target { get; init; }

    public required string Summary { get; init; }

    /// <summary>Reverses the change.</summary>
    public required Func<ChangeRun, Task<ChangeResult>> Execute { get; init; }

    // The fields below change under the book's lock.

    /// <summary>Where it stands in the order the book took its entries; what lists them oldest first.</summary>
    public long Order { get; set; }

    public HeldState State { get; set; } = HeldState.Waiting;

    /// <summary>One of <see cref="ConfirmationStatuses"/> once settled.</summary>
    public string? Status { get; set; }

    public DateTimeOffset? SettledAt { get; set; }

    public PendingConfirmation Describe() => new()
    {
        Handle = Handle,
        Kind = ConfirmationKinds.Change,
        Edits = Edits,
        Payload = Payload,
        Verb = Verb,
        Subject = Subject,
        Target = Target,
        Summary = Summary,
        ExpiresAt = DateTimeOffset.MaxValue,
    };
}

/// <summary>What asking for a change by its handle came to.</summary>
internal enum ClaimOutcome
{
    /// <summary>The change is the caller's to keep or undo, and is now taken.</summary>
    Claimed,

    /// <summary>No such handle, or one past the retention window.</summary>
    Unknown,

    /// <summary>The handle belongs to somebody else. It is left standing: a wrong guess must not touch a change its owner is about to decide.</summary>
    NotYours,

    /// <summary>Already decided, by a press that got there first.</summary>
    Handled,
}

/// <summary>
/// The changes tools made for their people that the person may still undo, in memory and decided once by
/// their handle.
/// </summary>
/// <remarks>
/// <para>
/// <b>The handle is the capability.</b> A surface holds only the handle, so it is minted from a
/// cryptographic source and carries nothing about what it undoes: 16 random bytes in 32 hex characters,
/// which fits every surface's identifier limit.
/// </para>
/// <para>
/// <b>A decision is single-use.</b> An undo pressed twice would reverse twice, so whichever press arrives
/// first takes it and the others are told it was handled.
/// </para>
/// <para>
/// <b>The harness keeps what the book forgets.</b> A change outlives a restart of the plugin: the harness
/// keeps its payload with the conversation, and a change the book no longer holds is held again from there
/// (<see cref="Restore"/>).
/// </para>
/// </remarks>
internal sealed class ConfirmationBook(TimeProvider clock, IOptions<AssistantPluginOptions> options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HeldAction> _held = new(StringComparer.Ordinal);
    private long _order;

    /// <summary>How many changes the book holds, settled ones included.</summary>
    public int Count
    {
        get { lock (_gate) return _held.Count; }
    }

    /// <summary>The wall clock the book reads.</summary>
    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>Holds a new change under a fresh handle and describes it.</summary>
    public PendingConfirmation Hold(
        PluginPerson stager, string conversationId, string verb, string subject, string target, string summary,
        Func<ChangeRun, Task<ChangeResult>> execute, IReadOnlyList<ChangeEdit>? edits = null,
        string? tool = null, System.Text.Json.JsonElement? payload = null)
    {
        var action = new HeldAction
        {
            Handle = NewHandle(),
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
            Execute = execute,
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
    /// Holds again a change the harness keeps and this book does not (the plugin restarted since it was
    /// made), with <paramref name="execute"/> bound to its tool, and returns the entry. One the book holds is
    /// returned as it is.
    /// </summary>
    public HeldAction Restore(
        PluginPerson owner, string conversationId, string tool, PendingConfirmation held,
        Func<ChangeRun, Task<ChangeResult>> execute)
    {
        lock (_gate)
        {
            if (_held.TryGetValue(held.Handle, out var known))
                return known;

            var action = new HeldAction
            {
                Handle = held.Handle,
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
                Execute = execute,
                Order = ++_order,
            };
            _held.Add(action.Handle, action);
            return action;
        }
    }

    /// <summary>The change under <paramref name="handle"/>, without taking it; null when the book has none.</summary>
    public HeldAction? Peek(string handle)
    {
        lock (_gate)
            return _held.GetValueOrDefault(handle);
    }

    /// <summary>The changes still waiting on a decision, oldest first.</summary>
    public IReadOnlyList<HeldAction> Waiting()
    {
        lock (_gate)
            return [.. _held.Values.Where(a => a.State == HeldState.Waiting).OrderBy(a => a.Order)];
    }

    /// <summary>The harness did not take the descriptor: nobody was shown the change, so nothing is left to decide.</summary>
    public void Discard(string handle)
    {
        lock (_gate)
            _held.Remove(handle);
    }

    /// <summary>
    /// Takes the change for <paramref name="subject"/>. Taking is what makes a decision single-use; a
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

            if (held.State != HeldState.Waiting)
                return ClaimOutcome.Handled;

            held.State = HeldState.Running;
            return ClaimOutcome.Claimed;
        }
    }

    /// <summary>Ends a claimed change with <paramref name="status"/>.</summary>
    public void Settle(HeldAction action, string status)
    {
        lock (_gate)
        {
            action.State = HeldState.Settled;
            action.Status = status;
            action.SettledAt = clock.GetUtcNow();
        }
    }

    // Settled entries stay for the retention window.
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
