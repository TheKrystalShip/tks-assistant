using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that promises to come back to the person later ("I'll let you know when it's ready", "I'll keep an eye
/// on it", "I'll remind you at six") in a conversation where nothing will bring the assistant back.
/// </summary>
/// <remarks>
/// <para>
/// Once a reply is sent the assistant stops running, and only a monitor, or work of the conversation that reports when it ends (a
/// sub-agent, a command in the background), wakes it again. A small model writes the promise
/// from the request as readily as it makes the monitor, and the person then waits for a message that never comes.
/// </para>
/// <para>
/// <b>Only a promise to tell, watch or act later is caught,</b> and only while none of those will wake it. An act is
/// promised for later when it hangs on something that happens outside the conversation ("I'll read each step as you move to
/// it"); one that hangs on the person's next words ("I'll import it once you confirm") is not, since those words start a turn.
/// A promise to look now ("I'll check the logs") is the deferred-look check's, and what the person may do ("let me know
/// if...") is no promise of the assistant's.
/// </para>
/// </remarks>
public static partial class UnbackedFollowUp
{
    /// <summary>Shown after the rejected reply, before it is taken back and written again.</summary>
    public const string RetryNotice = "\n\n(Setting up the follow-up instead of only promising it.)\n\n";

    /// <summary>Appended when the second attempt still promises with nothing set up.</summary>
    public const string Correction =
        "\n\n**Correction: nothing is set up to follow up on this.** I will not come back on my own; ask me again to check.";

    /// <summary>What the model is told when its reply promised <paramref name="promise"/> with nothing watching.</summary>
    public static string NudgeFor(string promise) =>
        $"Your previous reply promises to come back to the person (\"{promise}\"), but no monitor stands in this "
        + "conversation: once you reply you stop running and nothing will bring you back. Call monitor now to watch what you "
        + "promised, then reply. If it cannot be watched, write the reply again without the promise and tell the person to "
        + "ask again later.";

    // Up to three words between the modal and the verb ("I'll be sure to let you know", "I will also keep").
    private const string Between = @"(?:(?!not\b|never\b|n't\b)[a-z]+\s+){0,3}?";

    private const string Later =
        @"let\s+you\s+know|keep\s+(?:an\s+eye|watching|monitoring|checking|you\s+(?:posted|updated|informed))|notify\s+you|"
        + @"ping\s+you|alert\s+you|remind\s+you|message\s+you|get\s+back\s+to\s+you|check\s+(?:back|again\s+later|in\s+again)|"
        + @"(?:monitor|watch)\s+(?:it|the|for|this|that|them|its|their|his|her|\w+'s)|"
        + @"tell\s+you\s+(?:when|once|as\s+soon|if|the\s+moment|whenever)|update\s+you\s+(?:when|once|as\s+soon|if)";

    [GeneratedRegex(
        @"\b(?:I|we)(?:'ll|\s+will|\s+shall|'m\s+going\s+to|\s+am\s+going\s+to|'re\s+going\s+to)\s+" + Between + "(?:" + Later + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Promise();

    // The same said as going on now ("I'm still keeping an eye on it"), which the assistant is not once it has replied.
    [GeneratedRegex(
        @"\b(?:I|we)(?:'m|\s+am|'re|\s+are)\s+(?:(?:still|now|currently|also|already)\s+){0,2}"
        + @"(?:keeping\s+(?:an\s+eye|watch|you\s+(?:posted|updated|informed))|watching|monitoring)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoingOn();

    // What a clause hangs on when the person's next message brings it: their words, their choice or their wish.
    private const string Spoken =
        @"(?:confirm|tell|told|say|said|let\s+me|give|given|gave|share|send|sent|provide|repl|respond|answer|ask|approve|allow|agree|accept|"
        + @"decide|choose|chose|pick|select|specif|name|want|wish|like|prefer|need|ready\s+to|if\s+you|you(?:'re|\s+are)\s+ready)";

    private const string Happens =
        @"(?:once|when|whenever|as\s+soon\s+as|the\s+moment|(?:each|every)\s+time)\s+(?:you|he|she|they|it|the|that|your|there|everyone|everything)(?:'\w+)?\b";

    private const string NotSpoken = @"(?![^.!?\n]*\b" + Spoken + ")";

    private const string Will = @"\b(?:I|we)(?:'ll|\s+will)\s+(?!not\b|never\b)";

    // An act tied to what happens later, said before it or after it, or a wait for it.
    [GeneratedRegex(
        Will + @"[^.!?\n]{1,120}?\b" + NotSpoken + "(?:" + Happens + @"|as\s+you\s+(?:move|go|reach|get|progress|finish|start|step|work))"
        + "|" + Will + NotSpoken + @"[^.!?\n]{1,60}?\b(?:each|every)\s+(?:new|next)\b"
        + "|" + Will + NotSpoken + @"wait\s+(?:for|until)\b"
        + @"|\b" + NotSpoken + Happens + @"[^.!?\n]{1,120}?,?\s+" + Will,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActLater();

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex CodeSpan();

    /// <summary>The words of the first promise to come back later in <paramref name="reply"/>, or null when it makes none.</summary>
    public static string? In(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        foreach (var form in (Regex[])[Promise(), GoingOn(), ActLater()])
            if (form.Match(prose) is { Success: true } match)
                return match.Value;
        return null;
    }
}
