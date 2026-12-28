using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>Where in a turn a hook runs.</summary>
public enum HookPoint
{
    /// <summary>A call the model made is about to run.</summary>
    BeforeCall,

    /// <summary>A call ran, and the model has not read its result.</summary>
    AfterCall,

    /// <summary>The model stopped calling tools and wrote a reply the turn may end on.</summary>
    BeforeEnd,
}

/// <summary>
/// Code that runs at fixed points of a turn, whatever the model does (<see cref="AgentTurn.Hooks"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>A hook only narrows.</b> A call it lets go on still meets the permission rules and asks the person where they say so.
/// It changes neither a call's arguments nor its result.
/// </para>
/// <para>
/// <b>In order, one after another</b>, for each call and for each reply; the calls of one round run beside each other, so a hook
/// is safe to use from several at once. An instance belongs to one turn when it keeps anything of it.
/// </para>
/// <para>
/// <b>One that throws or runs past <see cref="Timeout"/> is broken</b>, and stops the turn (<see cref="HookFault"/>).
/// </para>
/// </remarks>
public interface ITurnHook
{
    /// <summary>A stable name, for the record and the host's switches.</summary>
    string Name { get; }

    /// <summary>The hook as a person reads it.</summary>
    string Title => Name;

    /// <summary>How long one run may take before the hook counts as broken.</summary>
    TimeSpan Timeout => TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many times one turn may be sent back by this hook (<see cref="EndVerdict.WantsRound"/>); past it the reply stands.
    /// </summary>
    int MaxSendBacks => 2;

    /// <summary>
    /// Whether its send-backs are held to its own limit alone, and use up nothing of what all hooks of a turn have together.
    /// </summary>
    bool CountsAlone => false;

    /// <summary>Whether the hook runs at <paramref name="point"/>, for a call of <paramref name="tool"/> where there is one.</summary>
    bool Sees(HookPoint point, string? tool);

    /// <summary>What becomes of a call about to run; null lets it go on.</summary>
    ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken) => default;

    /// <summary>What the model reads under the call's result; null adds nothing.</summary>
    ValueTask<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken) => default;

    /// <summary>What becomes of the reply; null lets the turn end on it.</summary>
    ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken) => default;
}

/// <summary>A call as a hook sees it.</summary>
/// <param name="Call">The call, repaired against the tool's schema.</param>
/// <param name="Tool">The tool's definition; null for a tool the turn does not offer.</param>
public sealed record HookCall(LlmToolCall Call, LlmToolDefinition? Tool);

/// <summary>A call's result as a hook sees it: the whole text, before any cut.</summary>
public sealed record HookResult(string Text, bool IsError);

/// <summary>A reply the turn may end on, as a hook sees it.</summary>
public sealed record HookReply
{
    /// <summary>The whole reply so far; empty when the model wrote nothing.</summary>
    public required string Text { get; init; }

    /// <summary>The turn's calls that have answered, in order.</summary>
    public required IReadOnlyList<RecordedToolCall> Calls { get; init; }

    /// <summary>The conversation's todo list; null when it has none.</summary>
    public IReadOnlyList<TodoItem>? Todos { get; init; }

    /// <summary>Whether the turn ends here whatever a hook answers: its steps are spent. Only what a verdict appends is used.</summary>
    public bool Closing { get; init; }
}

/// <summary>What a hook makes of a call: the fact that speaks against it. The words around the fact are the harness's (<see cref="HookText"/>).</summary>
public sealed record CallVerdict
{
    private CallVerdict(bool refuses, string fact, bool judged = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fact);
        Refuses = refuses;
        Judged = judged;
        Fact = fact;
    }

    /// <summary>Whether the call never runs; otherwise it is held back once, and a later call of the tool goes through.</summary>
    public bool Refuses { get; }

    /// <summary>Whether it was this call that was refused, for what is in it, rather than the tool: another call of it may run.</summary>
    public bool Judged { get; }

    /// <summary>What the model is told.</summary>
    public string Fact { get; }

    /// <summary>
    /// Holds the call back once so that the model reads <paramref name="fact"/> and decides again: a call of the same tool in a later
    /// round of the turn goes through.
    /// </summary>
    public static CallVerdict Hold(string fact) => new(false, fact);

    /// <summary>The call is not run, and neither is it when made again.</summary>
    public static CallVerdict Refuse(string fact) => new(true, fact);

    /// <summary>The call is not run for what is in it; one that differs is judged anew.</summary>
    public static CallVerdict Stop(string fact) => new(true, fact, judged: true);
}

/// <summary>What a hook makes of a reply.</summary>
public sealed record EndVerdict
{
    private EndVerdict()
    {
    }

    /// <summary>What the model reads before it goes on, whole; null when the turn is not sent back.</summary>
    public string? Note { get; private init; }

    /// <summary>What is appended to the reply, for the person.</summary>
    public string? Amendment { get; private init; }

    /// <summary>Whether the reply is taken back, so that the next one is the turn's first; otherwise it stands as the start.</summary>
    public bool TakesBack { get; private init; }

    /// <summary>The name and title of the check that spoke, on a hook that runs several; null records the hook's own.</summary>
    public (string Name, string Title)? Check { get; init; }

    /// <summary>What the hook found still open, for the record and a surface.</summary>
    public IReadOnlyList<string> Open { get; private init; } = [];

    /// <summary>Whether the turn goes on for another round.</summary>
    public bool WantsRound => Note is not null;

    /// <summary>The work goes on: the reply stands as the start of the turn's, and the model reads <paramref name="note"/>.</summary>
    public static EndVerdict Continue(string note, IReadOnlyList<string>? open = null) => new() { Note = note, Open = open ?? [] };

    /// <summary>The reply is taken back and written again, after <paramref name="note"/>; <paramref name="amendment"/> is shown until then.</summary>
    public static EndVerdict Rewrite(string note, string? amendment = null) => new() { Note = note, TakesBack = true, Amendment = amendment };

    /// <summary>The reply stands with <paramref name="amendment"/> appended.</summary>
    public static EndVerdict Amend(string amendment) => new() { Amendment = amendment };
}

/// <summary>A hook that broke, which stops the turn.</summary>
/// <param name="Hook">The hook's <see cref="ITurnHook.Name"/>.</param>
/// <param name="Title">The hook as a person reads it.</param>
/// <param name="Point">Where it was running.</param>
/// <param name="Reason">What went wrong, for the person who has to mend it.</param>
/// <param name="Tool">The tool of the call it was asked about; null at the turn's end.</param>
public sealed record HookFault(string Hook, string Title, HookPoint Point, string Reason, string? Tool = null);

/// <summary>
/// Thrown out of a hook that runs several checks, to name the one that broke: the person switches off or mends that one.
/// </summary>
public sealed class HookBrokeException(string hook, string title, Exception inner) : Exception(inner.Message, inner)
{
    public string Hook { get; } = hook;

    public string Title { get; } = title;
}
