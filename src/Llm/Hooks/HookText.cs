using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>
/// The harness's words around what a hook says. A hook gives a fact, and every hook's fact reaches the model in the same frame.
/// </summary>
public static class HookText
{
    /// <summary>The most of a hook's fact the model reads, in characters.</summary>
    public const int MaxFactChars = 2000;

    /// <summary>A call held back once.</summary>
    public static string Held(string tool, string fact) =>
        $"Nothing was done yet: {tool} was held back so that you read this first.\n{Cut(fact)}\nIf the call is still right, make it again and it runs.";

    /// <summary>A call that does not run.</summary>
    public static string Refused(string tool, string fact) =>
        $"Nothing was done: {tool} is not allowed here.\n{Cut(fact)}\nMaking the same call again changes nothing.";

    /// <summary>
    /// A call that does not run for what is in it. The reason comes first, and the person's yes is ruled out: a model whose tool asks before it acts reads a
    /// call that was only stopped as one waiting for it.
    /// </summary>
    public static string Stopped(string tool, string fact) =>
        $"Refused: {Cut(fact)}\n{tool} did not run and nothing was changed. "
        + "This is a rule of this host, not a question for the person: their confirmation does not change it.";

    /// <summary>What the model reads of <paramref name="verdict"/> on a call of <paramref name="tool"/>.</summary>
    public static string Of(string tool, CallVerdict verdict) =>
        !verdict.Refuses ? Held(tool, verdict.Fact) : verdict.Judged ? Stopped(tool, verdict.Fact) : Refused(tool, verdict.Fact);

    /// <summary>Why a hook past its time is broken.</summary>
    public static string TooLong(TimeSpan timeout) => $"it did not answer within {timeout.TotalSeconds:0} seconds.";

    /// <summary>A reply taken back by what a hook found in it.</summary>
    public static string TakenBack(string fact) => ReplyReview.Retry(Cut(fact)).FramedNudge;

    /// <summary>What a hook adds under a result.</summary>
    public static string Note(string fact) => $"[Note: {Cut(fact)}]";

    /// <summary>What stands as the result of a call that did not run because a hook broke before it.</summary>
    public const string NotRun = "This call was not run: the turn stopped before it. Nothing was changed by it.";

    /// <summary>What a broken hook that stops the turn is recorded as, with its reason.</summary>
    public static string Broken(HookFault fault) => $"{BrokenFor(fault).TrimEnd('.')}: {fault.Reason}";

    /// <summary>
    /// What the person reads when a broken hook stops the turn. The reason is not in it: a script's own words may name what is only for
    /// whoever mends it.
    /// </summary>
    public static string BrokenFor(HookFault fault) => fault.Point switch
    {
        HookPoint.BeforeCall => $"The hook \"{fault.Title}\" broke before {fault.Tool} ran, so it was not run.",
        HookPoint.AfterCall => $"The hook \"{fault.Title}\" broke after {fault.Tool} ran.",
        _ => $"The hook \"{fault.Title}\" broke while it checked the answer, so the answer is not checked.",
    };

    private static string Cut(string fact)
    {
        var text = fact.Trim();
        return text.Length <= MaxFactChars ? text : text[..MaxFactChars] + " [cut]";
    }
}
