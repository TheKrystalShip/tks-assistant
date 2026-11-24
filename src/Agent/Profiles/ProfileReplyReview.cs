using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Profiles;

/// <summary>
/// The reply review of one turn, driven by a plugin's profile: it composes the harness's own checks
/// from the data the profile carries and returns the function <see cref="AgentTurn.ReviewReply"/> takes.
/// </summary>
/// <remarks>
/// <para>
/// The checks, in the order they are asked, are the deferred-look check (a reply that stops on a
/// promise or an offer to look something up, asked when the profile has tools;
/// <see cref="DeferredLook"/>), the deferred-offer check (a reply that offers an action instead of
/// calling the tool, on a turn that acted on nothing, in the profile's offered verbs, asked when the profile
/// has a tool that acts; <see cref="DeferredOffer"/>), the figures check (a number of four digits or more in
/// the reply that no tool reported; <see cref="ProfileGuards.FabricatedFigures"/>) and the
/// unbacked-action check (a first-person claim of having acted on a turn that acted on nothing,
/// in the words of <see cref="ProfileGuards.ActionClaims"/>) and one check for each of the profile's
/// <see cref="ProfileGuards.Claims"/> (a name in the reply that no tool returned). Each gets a second
/// attempt and then a correction appended to the reply (<see cref="ReplyGuard"/>).
/// </para>
/// <para>
/// The figures check reads the turn's <see cref="MeasuredValues"/>. Open it with <see cref="BeginTurn"/>
/// in the flow the turn runs on, seeded with the prompt, the context and the system prompt, and wrap
/// the turn's dispatcher in a <see cref="MeasuringToolDispatcher"/> so every tool result reaches it.
/// </para>
/// </remarks>
public static class ProfileReplyReview
{
    /// <summary>Appended when the claim survives its second attempt and the profile gives no sentence of its own.</summary>
    public const string DefaultCorrection =
        "\n\n**Correction:** nothing was done in this reply, so no action has run. Ask again if you want it done.";

    /// <summary>Shown after the reply on screen when the turn is given a second attempt and the profile gives no sentence of its own.</summary>
    public const string DefaultRetryNotice =
        "\n\n(That reply said an action had been taken when none had. Trying again.)";

    private static readonly ConcurrentDictionary<string, UnbackedActionClaim> Claims = new(StringComparer.Ordinal);

    /// <summary>Opens the turn's measured-values ledger; dispose to close. See <see cref="MeasuredValues.BeginTurn"/>.</summary>
    public static IDisposable BeginTurn(params string?[] seed) => MeasuredValues.BeginTurn(seed);

    /// <summary>The review for a turn that was asked <paramref name="userPrompt"/>.</summary>
    /// <param name="profile">The profile whose guard data drives the checks.</param>
    /// <param name="userPrompt">The request, restated to the model when it is sent back.</param>
    /// <param name="turnActed">Whether the turn has acted on anything yet, read when a reply is reviewed.</param>
    /// <param name="observed">Told of every fault and what was done about it, for the host's log and record.</param>
    /// <param name="turnRefused">Whether a call of the turn was refused by a rule or the person, read when a reply is reviewed.</param>
    public static Func<string, ReplyReview> Create(
        PluginProfile profile,
        string userPrompt,
        Func<bool> turnActed,
        Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null,
        Func<bool>? turnRefused = null) =>
        ReplyGuard.Review(Checks(profile, userPrompt, turnActed, turnRefused), observed);

    /// <summary>The review for a turn gated by <paramref name="gate"/>, which knows whether the turn acted.</summary>
    public static Func<string, ReplyReview> Create(
        PluginProfile profile,
        string userPrompt,
        ProfileGate gate,
        Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null,
        Func<bool>? turnRefused = null) =>
        Create(profile, userPrompt, () => gate.Acted, observed, turnRefused);

    /// <summary>The checks the profile asks for, in the order they are asked.</summary>
    public static IReadOnlyList<ReplyCheck> Checks(
        PluginProfile profile, string userPrompt, Func<bool> turnActed, Func<bool>? turnRefused = null)
    {
        var guards = profile.Guards ?? new ProfileGuards();
        var checks = new List<ReplyCheck>();

        // Whether the work was done comes before how it was described.
        checks.Add(ReplyChecks.UnreadResults());
        if (profile.Tools.Count > 0)
            checks.Add(ReplyChecks.DeferredLook());

        if (guards.ActionClaims is { OfferedVerbs.Count: > 0 } offered
            && profile.Tools.Any(t => t.Class is ToolClasses.Write or ToolClasses.Reversible))
            checks.Add(ReplyChecks.DeferredOffer(DeferredOffer.For(Alternation(offered.OfferedVerbs)), turnActed));

        if (guards.FabricatedFigures)
            checks.Add(ReplyChecks.FabricatedFigures());

        if (guards.ActionClaims is { } claims && (claims.CompletedVerbs.Count > 0 || claims.ClaimPhrases is { Count: > 0 }))
            checks.Add(ReplyChecks.UnbackedAction(ClaimFor(claims), userPrompt, turnActed, turnRefused));

        foreach (var pattern in guards.Claims ?? [])
            checks.Add(ReplyChecks.UnsupportedClaims(new UnsupportedClaim(pattern), userPrompt));

        return checks;
    }

    private static UnbackedActionClaim ClaimFor(ActionClaimGuard guard)
    {
        var correction = string.IsNullOrWhiteSpace(guard.Correction) ? DefaultCorrection : guard.Correction;
        var retryNotice = string.IsNullOrWhiteSpace(guard.RetryNotice) ? DefaultRetryNotice : guard.RetryNotice;
        var phrases = guard.ClaimPhrases ?? [];
        var key = string.Join(
            '\u0001', [.. guard.CompletedVerbs, "|", .. guard.OfferedVerbs, "|", .. phrases, "|", correction, retryNotice]);

        return Claims.GetOrAdd(key, _ => new UnbackedActionClaim(new ActionClaimWords
        {
            CompletedVerbs = Alternation(guard.CompletedVerbs),
            OfferedVerbs = Alternation(guard.OfferedVerbs),
            ClaimPhrases = Alternation(phrases),
            Correction = correction,
            RetryNotice = retryNotice,
        }));
    }

    /// <summary>
    /// A regular-expression alternation of plain verbs: each is matched literally, a space in a phrase
    /// matching any run of spaces and hyphens. An empty list is an alternation that matches nothing.
    /// </summary>
    internal static string Alternation(IReadOnlyList<string> verbs)
    {
        if (verbs.Count == 0)
            return "(?!)";

        var pattern = new StringBuilder();
        foreach (var verb in verbs)
        {
            if (pattern.Length > 0)
                pattern.Append('|');
            pattern.Append(Regex.Escape(verb.Trim()).Replace("\\ ", "[ -]+", StringComparison.Ordinal));
        }

        return pattern.ToString();
    }
}
