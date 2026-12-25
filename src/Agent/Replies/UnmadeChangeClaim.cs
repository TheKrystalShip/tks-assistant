using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that says a change was made in a turn where none was: "I've updated the setting", "The draft has been
/// submitted", while every change the turn tried failed or the person said no to it.
/// </summary>
/// <remarks>
/// <para>
/// A small model that called a tool to change something writes its reply from the request as often as from the result:
/// the call failed or was rejected, and the reply still reports the change done. The person then believes something
/// that is not so, and nothing in the reply lets them catch it.
/// </para>
/// <para>
/// <b>Only a claim in a turn that made no change is caught.</b> A turn that made one change may describe it. A turn that
/// tried none may describe one an earlier turn made, so it is caught on a claim of a change made just now, and on any
/// first-person claim (<see cref="OwnIn"/>) while the conversation holds no change it could mean;
/// <see cref="MeasuredValues"/> counts them. The claim is a first-person
/// account of a finished change ("I've saved", "I set", "I have added") or a passive one ("has been updated", "is now
/// set"); a statement of what was not done ("I haven't changed it") is no claim.
/// </para>
/// </remarks>
public static partial class UnmadeChangeClaim
{
    /// <summary>Shown after the rejected reply, before it is taken back and written again.</summary>
    public const string RetryNotice = "\n\n*(Correction: that change was not made. Saying what happened instead.)*\n\n";

    /// <summary>Appended when the second attempt still claims the change.</summary>
    public const string Correction =
        "\n\n**Correction: no change was made in this turn.** The change above was not done; ask me again to try it.";

    /// <summary>What the model is told when its reply claimed <paramref name="claim"/> in a turn that made no change.</summary>
    public static string NudgeFor(string claim) =>
        $"Your previous reply says a change was made (\"{claim}\"), but no change was made in this turn: every change you "
        + "tried failed or the person said no to it. Write the reply again: say what was not done and why, in the words of "
        + "the results.";

    /// <summary>
    /// What the model is told when its reply claimed <paramref name="claim"/> and the change it tried was turned away before it
    /// ran: the person still wants it, and no one refused it, so it is asked to do it.
    /// </summary>
    public static string NudgeForTurnedAway(string claim) =>
        $"Your previous reply says it is done (\"{claim}\"), but nothing was done: your call was turned away before it ran. "
        + "Do it now: call the tool that does what the person asked. If none does, say that it was not done.";

    /// <summary>The words of the first claim of a finished change in <paramref name="reply"/>, or null when it makes none.</summary>
    public static string? In(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        var match = Claim().Match(prose);
        return match.Success ? match.Value : null;
    }

    /// <summary>
    /// The words of the first claim in <paramref name="reply"/> that a change was made just now ("I have now created", "I've
    /// just updated", "has now been saved"), or null. A turn that called no tool that makes changes may still describe one an
    /// earlier turn made, so only a claim of the present moment is a false one there.
    /// </summary>
    public static string? NowIn(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        var match = Now().Match(prose);
        return match.Success ? match.Value : null;
    }

    /// <summary>
    /// The words of the first claim in <paramref name="reply"/> that the assistant itself made a change ("I've added", "I have
    /// set up"), or null. Left out are a change it places in the past ("I've already saved it"), one it only supposes ("once
    /// I've added it"), and one the reply itself carries, as a text it reworked and shows ("I've updated the list:").
    /// </summary>
    public static string? OwnIn(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        foreach (Match match in Own().Matches(prose))
        {
            if (!Carried().IsMatch(prose[(match.Index + match.Length)..]))
                return match.Value;
        }

        return null;
    }

    /// <summary>
    /// What the model is told when its reply claimed <paramref name="claim"/> and no tool that makes changes was called in the
    /// conversation: the person asked for it and nothing stands in its way, so it is asked to do it.
    /// </summary>
    public static string NudgeForUncalled(string claim) =>
        $"Your previous reply says it is done (\"{claim}\"), but nothing was done: you called no tool that makes changes. "
        + "Do it now: call the tool that does what the person asked. If none does, say that it was not done.";

    /// <summary>What the model is told when its reply claimed <paramref name="claim"/> in a turn that called no tool that makes changes.</summary>
    public static string NudgeForUntried(string claim) =>
        $"Your previous reply says a change was made just now (\"{claim}\"), but you called no tool that makes changes in "
        + "this turn, so nothing was made. Write the reply again: either make the change with the tool, or say what has "
        + "not been done.";

    // What a finished change is called in a reply.
    private const string Done =
        "added|applied|assigned|backed up|built|changed|configured|copied|created|deleted|disabled|drafted|edited|enabled|"
        + "filled|generated|granted|imported|installed|kept|kicked|launched|made|moved|prepared|registered|remembered|removed|renamed|"
        + "replaced|reported|restarted|restored|saved|scheduled|sent|set up|set|started|stopped|stored|submitted|switched|"
        + "turned|updated|uploaded|written|wrote";

    [GeneratedRegex(@"\b(?:(?:I'?ve|I have|I)\s+(?:just\s+|now\s+|also\s+|successfully\s+)?(?:" + Done + @")"
        + @"|(?:has|have)\s+(?:now\s+)?been\s+(?:successfully\s+)?(?:" + Done + @")"
        + @"|(?:is|are)\s+now\s+(?:set|saved|installed|running|stopped|updated|changed))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Claim();

    [GeneratedRegex(@"\b(?:(?:I'?ve|I have|I)\s+(?:just|now|just now)\s+(?:" + Done + @")"
        + @"|(?:has|have)\s+(?:just\s+|now\s+)been\s+(?:successfully\s+)?(?:" + Done + @"))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Now();

    // The perfect tense alone: "I set" and "I made" also say what the assistant does.
    [GeneratedRegex(@"(?<!\b(?:once|when|after|until|if|unless|before|whether|what|that)\s+)\b(?:I'?ve|I have)\s+"
        + @"(?:just\s+|now\s+|also\s+|successfully\s+)?(?:" + Done + @")\b"
        + @"(?![^.!?\n]*\b(?:already|earlier|before|previously|yesterday|ago)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Own();

    // What follows a claim when the reply holds the work itself: a colon and its text, a list, a table, a quote or a code block.
    [GeneratedRegex(@"^[^.!?\n]*:(?:\s|$)|^\s*(?:[-*|>]|\d+[.)]\s|```)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Carried();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex CodeSpan();
}
