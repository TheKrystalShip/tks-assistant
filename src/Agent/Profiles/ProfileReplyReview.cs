using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Profiles;

/// <summary>
/// The reply review of one turn, driven by an agent's profile: it composes the harness's own checks and
/// returns the function a <see cref="TheKrystalShip.Llm.Hooks.ReplyReviewHook"/> takes.
/// </summary>
/// <remarks>
/// <para>
/// The checks, in the order they are asked, are the unmade-change check (a reply that says a change was made in a turn
/// whose every change failed or was refused, or in a conversation that holds none, asked when the profile has a tool that makes changes), the unread-results check (a reply that gives up while the
/// latest search pointed at a page it did not read), the unbacked follow-up check (a reply that promises to come back later
/// while no monitor stands, asked when the harness offers monitors), the deferred-look check (a reply that stops on a promise
/// or an offer to look something up, asked when the profile has tools and the host keeps the check on) and the figures check (a number of four
/// digits or more in the reply that no tool reported; <see cref="ProfileGuards.FabricatedFigures"/>). Each gets a
/// second attempt and then a correction appended to the reply (<see cref="ReplyGuard"/>).
/// </para>
/// <para>
/// The figures check reads the turn's <see cref="MeasuredValues"/>. Open it with <see cref="BeginTurn"/>
/// in the flow the turn runs on, seeded with the prompt, the context and the system prompt, and wrap
/// the turn's dispatcher in a <see cref="MeasuringToolDispatcher"/> so every tool result reaches it.
/// </para>
/// </remarks>
public static class ProfileReplyReview
{
    /// <summary>Opens the turn's measured-values ledger; dispose to close. See <see cref="MeasuredValues.BeginTurn"/>.</summary>
    public static IDisposable BeginTurn(params string?[] seed) => MeasuredValues.BeginTurn(seed);

    /// <summary>The review for a turn.</summary>
    /// <param name="profile">The profile whose guard data drives the checks.</param>
    /// <param name="observed">Told of every fault and what was done about it, for the host's log and record.</param>
    /// <param name="deferredLook">Whether the host holds replies to the deferred-look check.</param>
    /// <param name="watching">
    /// Whether something will bring the assistant back to the turn's conversation, for a harness that offers monitors: one that
    /// stands, or work that reports when it ends. With it the unbacked follow-up check is asked.
    /// </param>
    /// <param name="on">Whether a check is asked, by its name; null asks every one.</param>
    public static Func<string, ReplyReview> Create(
        PluginProfile profile, Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null, bool deferredLook = true,
        Func<bool>? watching = null, Func<string, bool>? on = null) =>
        ReplyGuard.Review([.. Checks(profile, deferredLook, watching).Where(c => on?.Invoke(c.Name) != false)], observed);

    /// <summary>
    /// The checks the profile asks for, in the order they are asked; the deferred-look check among them when
    /// <paramref name="deferredLook"/> is set.
    /// </summary>
    public static IReadOnlyList<ReplyCheck> Checks(PluginProfile profile, bool deferredLook = true, Func<bool>? watching = null)
    {
        var guards = profile.Guards ?? new ProfileGuards();
        var checks = new List<ReplyCheck>();

        // Whether a change was made is asked first: a reply misreporting one has nothing worth reviewing the rest of. An agent with the
        // person's memory has the harness's tools that write it, whatever tools it has of its own.
        if (profile.Memory != false || profile.Tools.Any(t => t.Class is ToolClasses.Write or ToolClasses.Reversible) || profile.Mount is { Writable: true })
            checks.Add(ReplyChecks.UnmadeChange());

        checks.Add(ReplyChecks.UnreadResults());

        if (watching is not null)
            checks.Add(ReplyChecks.UnbackedFollowUpCheck(watching));

        if (deferredLook && profile.Tools.Count > 0)
            checks.Add(ReplyChecks.DeferredLook());

        if (guards.FabricatedFigures)
            checks.Add(ReplyChecks.FabricatedFigures());

        return checks;
    }
}
