using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that offers to propose an action instead of proposing it: "Would you like me to
/// change it?", "If you'd like, I can update the proposal", "I can restart it if you want".
/// </summary>
/// <remarks>
/// <para>
/// A proposal waits for the person's confirmation, so it is already the question. A reply that asks
/// first costs the person a turn of "yes" and then the confirmation as well. When the person has a real
/// choice to make, the assistant's question tool asks it with the alternatives laid out. An offer of a
/// step the person never asked for is an offer of more help, and the second attempt leaves it out.
/// </para>
/// <para>
/// <b>The verbs are the assistant's own.</b> A game server is restarted, a film is paused; the offered
/// verbs a profile declares for its action claims are the words its offers are made in.
/// </para>
/// </remarks>
public sealed class DeferredOffer
{
    /// <summary>Shown after the rejected reply, before it is taken back and written again.</summary>
    public const string RetryNotice = "\n\n(Proposing it instead of offering to.)\n\n";

    private const string Between = @"(?:(?!not\b|never\b|only\b|n't\b)[a-z]+\s+){0,2}?";

    private static readonly ConcurrentDictionary<string, DeferredOffer> Built = new(StringComparer.Ordinal);

    private readonly Regex _offer;

    private DeferredOffer(string verbs)
    {
        // "Would you like me to do that?" offers whatever the reply named before it.
        var verb = "(?:" + string.Join('|', Forms(verbs + "|propose")) + @"|do[ ](?:that|it|this|so)|go[ ]ahead|proceed)\b";
        _offer = new Regex(
            @"\b(?:would you like me to|do you want me to|want me to|shall I|should I)\s+" + Between + verb
            + @"|\bif you(?:'d|\s+would)?\s+(?:like|want)(?:\s+me\s+to)?[^.?!\n]*?\bI(?:'ll|\s+will|\s+can|\s+could)\s+" + Between + verb
            + @"|\bI(?:'ll|\s+will|\s+can|\s+could)\s+" + Between + verb + @"[^.?!\n]*?\bif you(?:'d|\s+would)?\s+(?:like|want|prefer)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Each verb of the alternation as written and in its -ing forms, which "try restarting it" and
    /// "start changing" are offered in: restart, restarting; change, changing; stop, stopping.
    /// </summary>
    private static IEnumerable<string> Forms(string verbs)
    {
        foreach (var verb in verbs.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            yield return verb;
            if (!char.IsLetter(verb[^1]))
                continue;
            yield return verb + "ing";
            yield return verb[^1] == 'e' ? verb[..^1] + "ing" : verb + verb[^1] + "ing";
        }
    }

    /// <summary>The detector for an assistant whose offers are made with <paramref name="verbs"/>, a regular-expression alternation.</summary>
    public static DeferredOffer For(string verbs) => Built.GetOrAdd(verbs, v => new DeferredOffer(v));

    /// <summary>The words of the first offer in <paramref name="reply"/>, or null when it makes none.</summary>
    public string? In(string reply)
    {
        var match = _offer.Match(reply.Replace('’', '\''));
        return match.Success ? match.Value : null;
    }

    /// <summary>What the model is told when its reply stopped on <paramref name="offer"/>.</summary>
    public static string NudgeFor(string offer) =>
        $"Your previous reply offered an "
        + $"action instead of proposing it (\"{offer}\"). When the person asked for that "
        + "action, or it is the fix for what they asked about, call the tool now and propose it, with real "
        + "values: a proposal waits for their confirmation, so it is already the question. When they did not "
        + "ask for it, write the reply again without the offer. When they have to choose between real "
        + "alternatives, ask with ask_question.";
}
