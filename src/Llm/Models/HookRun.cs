using TheKrystalShip.Llm.Hooks;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One time a hook of the turn had something to say, kept with the turn.
/// </summary>
/// <param name="Hook">The hook's name.</param>
/// <param name="Title">The hook as a person reads it.</param>
/// <param name="Point">One of <see cref="HookPoints"/>.</param>
/// <param name="Answer">One of <see cref="HookAnswers"/>.</param>
/// <param name="Tool">The tool of the call it was about; null at the turn's end.</param>
/// <param name="CallId">That call's id.</param>
/// <param name="DurationMs">How long it took.</param>
/// <param name="At">When it answered.</param>
/// <param name="Reason">On one that broke, what went wrong.</param>
/// <param name="After">At the turn's end, how many of its calls had answered.</param>
public sealed record HookRun(
    string Hook, string Title, string Point, string Answer, string? Tool, string? CallId, long DurationMs, DateTimeOffset At, string? Reason = null,
    int? After = null);

/// <summary>The names of the points a hook runs at, as they are recorded and sent.</summary>
public static class HookPoints
{
    public const string BeforeCall = "before-call";
    public const string AfterCall = "after-call";
    public const string BeforeEnd = "before-end";

    public static string NameOf(HookPoint point) => point switch
    {
        HookPoint.BeforeCall => BeforeCall,
        HookPoint.AfterCall => AfterCall,
        _ => BeforeEnd,
    };
}

/// <summary>What a hook came to, as it is recorded.</summary>
public static class HookAnswers
{
    /// <summary>The call was held back once.</summary>
    public const string Held = "held";

    /// <summary>The call was not run.</summary>
    public const string Refused = "refused";

    /// <summary>A note was put under the result.</summary>
    public const string Noted = "noted";

    /// <summary>The turn went on, the reply standing as its start.</summary>
    public const string Continued = "continued";

    /// <summary>The reply was taken back and written again.</summary>
    public const string TakenBack = "taken-back";

    /// <summary>The reply was corrected by what was appended to it.</summary>
    public const string Amended = "amended";

    /// <summary>The hook broke and the turn stopped.</summary>
    public const string Broke = "broke";
}
