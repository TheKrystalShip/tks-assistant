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
/// <b>Only a claim in a turn that made no change is caught.</b> A turn that made one change may describe it, and a turn
/// that tried no change has nothing to misreport; <see cref="MeasuredValues"/> counts both. The claim is a first-person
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

    /// <summary>The words of the first claim of a finished change in <paramref name="reply"/>, or null when it makes none.</summary>
    public static string? In(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        var match = Claim().Match(prose);
        return match.Success ? match.Value : null;
    }

    // What a finished change is called in a reply.
    private const string Done =
        "added|applied|backed up|changed|copied|created|deleted|drafted|edited|filled|imported|installed|kicked|made|"
        + "moved|removed|renamed|replaced|reported|restarted|restored|saved|scheduled|sent|set|started|stopped|submitted|"
        + "switched|turned|updated|uploaded|written|wrote";

    [GeneratedRegex(@"\b(?:(?:I'?ve|I have|I)\s+(?:just\s+|now\s+|also\s+|successfully\s+)?(?:" + Done + @")"
        + @"|(?:has|have)\s+(?:now\s+)?been\s+(?:successfully\s+)?(?:" + Done + @")"
        + @"|(?:is|are)\s+now\s+(?:set|saved|installed|running|stopped|updated|changed))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Claim();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex CodeSpan();
}
