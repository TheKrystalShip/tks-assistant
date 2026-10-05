using TheKrystalShip.Agent.Confirmations;

namespace TheKrystalShip.Agent.Service.Push;

/// <summary>An action waiting on somebody, with what an announcement needs to say about it.</summary>
/// <param name="Handle">The handle the action is redeemed by — what a notification's buttons point at.</param>
/// <param name="Stager">Who it is waiting on.</param>
/// <param name="Action">The host's own held action.</param>
/// <param name="ExpiresAt">When it lapses, which is also when every button pointing at it dies.</param>
public sealed record WaitingAction<TAction>(
    string Handle,
    ConfirmationStager Stager,
    TAction Action,
    DateTimeOffset ExpiresAt);

/// <summary>How a held action reads on a lock screen.</summary>
/// <param name="Verb">The operation, lower-case, as every surface names it ("restart", "back up").</param>
/// <param name="Subject">What the question names: "Restart <c>Subject</c>?".</param>
/// <param name="Target">What the verdict names once it has run: "Restart <c>Target</c> — done".</param>
public sealed record PushedActionWords(string Verb, string Subject, string Target);

/// <summary>What running an approved action came to.</summary>
/// <param name="Ok">Whether it did what it was asked to.</param>
/// <param name="Summary">The sentence the verdict carries.</param>
public sealed record HeldActionOutcome(bool Ok, string Summary);

/// <summary>
/// What a host supplies so its held actions can be announced and approved from a notification: where
/// they wait, how they read, whether the person may still run one, and how one is run.
/// </summary>
/// <typeparam name="TAction">The host's own held action.</typeparam>
/// <remarks>
/// <para>
/// The announcing, the buttons and their single-use handles are this package's; everything about the
/// action itself is the host's. Nothing here decides whether somebody may perform an action — the route
/// asks <see cref="AllowedAsync"/> at the tap and the host decides again when <see cref="ExecuteAsync"/>
/// runs it, because a grant removed since staging is gone at both.
/// </para>
/// <para>Registered as a singleton.</para>
/// </remarks>
public interface IConfirmationPushHost<TAction>
{
    /// <summary>
    /// Actions still waiting, which may be announced and have not been. Expired ones are excluded:
    /// announcing one would produce a notification whose buttons are dead before it is drawn.
    /// </summary>
    IReadOnlyList<WaitingAction<TAction>> Unannounced();

    /// <summary>Record that <paramref name="handle"/> has been announced, so it is announced once.</summary>
    void MarkAnnounced(string handle);

    /// <summary>Whether <paramref name="userId"/> has been at one of their surfaces within <paramref name="grace"/>.</summary>
    /// <remarks>Every surface shows a waiting action inline, so somebody present is not interrupted.</remarks>
    bool PresentWithin(string userId, TimeSpan grace);

    /// <summary>How <paramref name="action"/> reads in a notification.</summary>
    PushedActionWords Describe(TAction action);

    /// <summary>
    /// Redeem <paramref name="handle"/> for <paramref name="caller"/>, consuming it. False for an unknown
    /// handle, one already redeemed, one past its expiry and one belonging to somebody else alike.
    /// </summary>
    bool TryTake(string handle, AssistantCaller caller, out TAction action);

    /// <summary>Whether <paramref name="caller"/> may run <paramref name="action"/>, as of now.</summary>
    ValueTask<bool> AllowedAsync(TAction action, AssistantCaller caller, CancellationToken ct);

    /// <summary>Run an action somebody approved from a notification.</summary>
    /// <param name="action">The action, taken by <see cref="TryTake"/>.</param>
    /// <param name="approver">Who approved it, as <see cref="IAssistantCallers.ResolveRecordedAsync"/> resolved them.</param>
    /// <param name="stager">What was recorded about who staged it, for attribution.</param>
    /// <param name="services">A scope of the run's own, outliving the request that carried the tap.</param>
    /// <param name="ct">The application's lifetime, which is all the run answers to.</param>
    Task<HeldActionOutcome> ExecuteAsync(
        TAction action,
        AssistantCaller approver,
        ConfirmationStager stager,
        IServiceProvider services,
        CancellationToken ct);
}
