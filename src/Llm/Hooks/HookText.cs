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

    /// <summary>What a hook adds under a result.</summary>
    public static string Note(string fact) => $"[Note: {Cut(fact)}]";

    /// <summary>What stands as the result of a call that did not run because a hook broke before it.</summary>
    public const string NotRun = "This call was not run: the turn stopped before it. Nothing was changed by it.";

    /// <summary>What the person reads when a broken hook stops the turn.</summary>
    public static string Broken(HookFault fault) => fault.Point switch
    {
        HookPoint.BeforeCall => $"The hook \"{fault.Title}\" broke before {fault.Tool} ran, so it was not run: {fault.Reason}",
        HookPoint.AfterCall => $"The hook \"{fault.Title}\" broke after {fault.Tool} ran: {fault.Reason}",
        _ => $"The hook \"{fault.Title}\" broke while it checked the answer, so the answer is not checked: {fault.Reason}",
    };

    private static string Cut(string fact)
    {
        var text = fact.Trim();
        return text.Length <= MaxFactChars ? text : text[..MaxFactChars] + " [cut]";
    }
}
