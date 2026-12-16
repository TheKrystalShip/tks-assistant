using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that ends the turn on a promise or an offer to look something up: "I'll check the
/// logs", "Would you like me to search for it?", "I am currently investigating".
/// </summary>
/// <remarks>
/// <para>
/// A reading costs the person nothing and needs nobody's permission, so a reply that stops to offer one
/// hands the person a turn of "yes" for work the assistant could have done. The model was told to call
/// the tool instead of writing that it will; this is the reply that did not.
/// </para>
/// <para>
/// <b>Only looking is caught.</b> An offer to act ("Would you like me to change it?") is how an action is
/// put to the person, and its verbs are not reading verbs. A statement of what the assistant can or
/// cannot reach ("I can check the status of a server", "I can only read files inside the server's folder", "I can't
/// check that path") promises nothing and is left alone, and so is an offer to look for something the person has yet to name ("Would
/// you like me to search for something more specific?"): nothing can be read until they say what.
/// </para>
/// </remarks>
public static partial class DeferredLook
{
    /// <summary>Shown after the rejected reply, before it is taken back and written again.</summary>
    public const string RetryNotice = "\n\n(Looking now instead of offering to.)\n\n";

    // The verbs of looking something up. "see", "find" and "confirm" stay out: "I can see it is running"
    // and "I could find no file" report what was read.
    private const string Look =
        @"check|look|search|read|investigate|inspect|examine|review|dig|explore|scan|query|browse|trace|pull[ ]up|go[ ]through";

    // After "would you like me to" a verb of finding out is only ever an offer.
    private const string Offered = Look + @"|find|see|verify|confirm|figure[ ]out";

    private const string Looking =
        @"checking|looking|searching|reading|investigating|inspecting|examining|reviewing|digging|exploring|scanning";

    // Looking at something the person has not named yet ("search for something more specific", "look into
    // anything else") is an offer only they can take up, and stays a question to them.
    private const string Open =
        @"(?!\s+(?:up\s+|into\s+|at\s+|for\s+|through\s+)?(?:something|anything|more|other|others|else|further)\b)";

    // Up to two words between the modal and the verb ("I will now check", "I'll also take a look"), none
    // of which turns the sentence into a statement of a limit.
    private const string Between = @"(?:(?!not\b|never\b|only\b|n't\b)[a-z]+\s+){0,2}?";

    // The work a reply promises to do next: finding what it lacks, or making what was asked. A promise to do it
    // once something happens ("I will create it once you confirm the name") waits on the person and is no stall.
    private const string Work =
        @"find|fetch|retrieve|gather|compile|prepare|create|draft|build|write|generate|put[ ]together|set[ ]up";

    private const string Unconditional = @"(?![^.!?\n]*\b(?:once|if|when|after|until|as soon as|unless)\b)";

    [GeneratedRegex(
        @"(?<![^.!?\n]*\b(?:once|if|when|after|until|unless)\b[^.!?\n]*)\b(?:I|we)(?:'ll|'m going to|\s+will|\s+am going to|\s+need to)\s+"
        + Between + "(?:" + Work + @")\b" + Unconditional
        + @"|\b(?:I|we)(?:'ll|'m going to|'re going to|\s+will|\s+shall|\s+am going to|\s+are going to|\s+need to)\s+"
        + Between + "(?:" + Look + @")\b" + Open
        + @"|\blet(?:'s|\s+me|\s+us)\s+" + Between + "(?:" + Look + @")\b" + Open
        + @"|\b(?:would you like me to|do you want me to|want me to|shall I|should I)\s+" + Between + "(?:" + Offered + @")\b" + Open
        + @"|\b(?:I am|I'm|we are|we're)\s+(?:currently\s+|now\s+|still\s+)?(?:" + Looking + @")\b"
        + @"|\bI(?:\s+would)?\s+recommend(?:\s+that)?\s+we\s+(?:" + Look + "|" + Looking + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Promise();

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex CodeSpan();

    /// <summary>The words of the first promise to look in <paramref name="reply"/>, or null when it makes none.</summary>
    public static string? In(string reply)
    {
        var prose = CodeSpan().Replace(reply.Replace('’', '\''), "");
        var match = Promise().Match(prose);
        return match.Success ? match.Value : null;
    }

    /// <summary>What the model is told when its reply stopped on <paramref name="promise"/>.</summary>
    public static string NudgeFor(string promise) =>
        $"Your previous reply stopped on a promise (\"{promise}\") instead of doing the work, and no tool ran in this "
        + "turn. Looking something up or making something with a tool needs nobody's permission: make those calls now, "
        + "follow what each result shows, then answer from what they returned. When the reply already answers the "
        + "request, write it again without the promise. When the work needs something from the person first, ask for "
        + "it. When nothing is left to do, say what is known and what is still unknown.";
}
