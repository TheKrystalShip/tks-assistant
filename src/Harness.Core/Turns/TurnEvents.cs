using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// One thing a turn did, as its log holds it for whoever shows the turn. They stay inside the harness: a client is told of them in the
/// messages of the Agent Client Protocol, a surface of ours more fully than any other (<c>Acp/SurfaceTurn</c>, <c>Acp/ShownTurn</c>).
/// </summary>
internal abstract record TurnEvent;

/// <summary>The turn was opened: the first event of every turn.</summary>
/// <param name="Unattended">Whether nobody started it: it runs unattended until it ends.</param>
/// <param name="Source">What started it when it was not the person.</param>
internal sealed record TurnAdmitted(bool Unattended, InputSource? Source) : TurnEvent;

/// <summary>The turn picks up where a restart of the harness left it. What came before is the steps it had written.</summary>
/// <param name="After">How many of its calls had answered.</param>
internal sealed record TurnResumed(int After) : TurnEvent;

/// <summary>A message the person steered into the turn was delivered, before the turn's next model call.</summary>
internal sealed record InputDelivered(string InputId, string Text, string? MessageId) : TurnEvent;

/// <summary>A stop gate sent the reply back and the turn goes on: what is written so far stands as the start of the reply.</summary>
/// <param name="Gate"><c>todo</c>: the todo list still had open items.</param>
/// <param name="Open">What it found still open.</param>
internal sealed record TurnGated(string Gate, IReadOnlyList<string> Open) : TurnEvent;

// ---- what is written ------------------------------------------------------------------------------

/// <summary>One slice of the reply.</summary>
internal sealed record TextWritten(string Text) : TurnEvent;

/// <summary>
/// The reply written so far is taken back, because it was rejected on review and is written again: what follows is the reply.
/// </summary>
/// <param name="Hook">The check that took it back.</param>
internal sealed record TextTakenBack(HistoryHook? Hook) : TurnEvent;

/// <summary>One slice of the model's reasoning.</summary>
internal sealed record ThoughtWritten(string Text) : TurnEvent;

/// <summary>One spoken sentence of a turn that is read aloud, in the order they were written; the last comes before the turn's end.</summary>
/// <param name="Mime">One of <see cref="SpeechMimeTypes"/>.</param>
/// <param name="Data">The audio, base64.</param>
/// <param name="Sentence">The words that are said.</param>
internal sealed record SentenceSpoken(string Mime, string Data, string Sentence) : TurnEvent;

// ---- what it works from ---------------------------------------------------------------------------

/// <summary>The saved entries put beside the person's message for the model to answer from, the best match first.</summary>
internal sealed record MemoryUsed(IReadOnlyList<MemoryUse> Entries) : TurnEvent;

/// <summary>The turns of past conversations put beside the person's message, at most three, the best first.</summary>
internal sealed record PastFound(IReadOnlyList<PastTurn> Turns) : TurnEvent;

/// <summary>The context is made smaller to fit the window.</summary>
/// <param name="Stage"><c>clearing</c> (old tool outputs give way to a placeholder) or <c>summarizing</c> (told before the model writes the summary).</param>
internal sealed record MakingRoom(string Stage) : TurnEvent;

/// <summary>One model request ended. One whose backend reported no usage has none.</summary>
internal sealed record StepEnded(TurnUsage Usage) : TurnEvent;

// ---- its calls ------------------------------------------------------------------------------------

/// <summary>The model called a tool, the harness's own or the agent's. A call refused before it ran has one too.</summary>
/// <param name="Title">The call as a person reads it; null when the tool declares no title.</param>
/// <param name="Class">One of <see cref="ToolClasses"/>.</param>
internal sealed record CallStarted(string CallId, string Tool, JsonElement Arguments, string? Title, string? Class) : TurnEvent;

/// <summary>A running tool reported a step.</summary>
internal sealed record CallProgressed(string CallId, string Tool, string Text) : TurnEvent;

/// <summary>What a call came to, however it ended.</summary>
/// <param name="Text">What the model was given.</param>
/// <param name="Card">The structured result a surface draws, untouched.</param>
/// <param name="Outcome">One line for a surface on what came of it.</param>
/// <param name="AllowedHere">Whether the conversation's own rules let it run without asking anyone.</param>
internal abstract record CallEnded(string CallId, string Tool, string Text, JsonElement? Card, long DurationMs, string? Outcome, bool AllowedHere) : TurnEvent;

/// <summary>A call answered.</summary>
internal sealed record CallSucceeded(string CallId, string Tool, string Text, JsonElement? Card, long DurationMs, string? Outcome, bool AllowedHere)
    : CallEnded(CallId, Tool, Text, Card, DurationMs, Outcome, AllowedHere);

/// <summary>A call failed, was refused, or was not answered in time.</summary>
/// <param name="Refused">
/// Whether it was refused on a rule and did not fail: the person may not do it, or the harness sent it back before it ran.
/// <c>Outcome</c>, when it is there, is why.
/// </param>
/// <param name="Hook">The hook that stopped it before it ran.</param>
internal sealed record CallFailed(
    string CallId, string Tool, string Text, JsonElement? Card, long DurationMs, string? Outcome, bool AllowedHere, bool Refused, HistoryHook? Hook)
    : CallEnded(CallId, Tool, Text, Card, DurationMs, Outcome, AllowedHere);

/// <summary>A call made a change the person may take back. Follows its end.</summary>
internal sealed record ChangeMade(string CallId, PendingConfirmation Confirmation) : TurnEvent;

/// <summary>The model, or one of the agent's tools, asked the person something. The turn ends, and their next message is the answer.</summary>
internal sealed record QuestionsAsked(string CallId, IReadOnlyList<AskedQuestion> Questions) : TurnEvent;

/// <summary>Where the picture is that a call of the turn draws.</summary>
/// <param name="Course">An <c>image.*</c> event, as the person is told of a picture they ordered themselves.</param>
internal sealed record PictureCourse(PersonEvent Course) : TurnEvent;

// ---- what waits on the person ---------------------------------------------------------------------

/// <summary>A call waits on the person's answer.</summary>
internal sealed record AskPut(PermissionRequest Request) : TurnEvent;

/// <summary>An ask was answered, and its call goes on from it.</summary>
/// <param name="Source">Where it was answered.</param>
internal sealed record AskAnswered(string RequestId, string CallId, string Reply, string? Message, string? Source, DateTimeOffset? RepliedAt) : TurnEvent;

// ---- its end --------------------------------------------------------------------------------------

/// <summary>The turn ended, one way or the other. Nothing follows.</summary>
internal abstract record TurnOver : TurnEvent;

/// <summary>The turn ended with a reply.</summary>
/// <param name="Text">The whole of it; empty when the turn ended on a tool result that ends it and wrote nothing.</param>
/// <param name="RecordId">The id its record has in the conversation; 0 when it could not be recorded.</param>
/// <param name="Outcome"><c>ok</c>, <c>capHit</c> (the loop guard or the step limit ended it, and the reply says why) or <c>empty</c>.</param>
internal sealed record TurnReplied(string Text, TurnUsage? Usage, long RecordId, string Outcome) : TurnOver
{
    /// <summary>
    /// The turns of past conversations the reply drew on, at most three and one for a conversation, the best first. The harness finds
    /// them by what the reply repeats, so the model never writes a link.
    /// </summary>
    public IReadOnlyList<PastTurn> Past { get; init; } = [];
}

/// <summary>The turn ended without a reply.</summary>
/// <param name="Code"><c>assistant_failed</c>, <c>interrupted</c> (a hook stopped it), <c>cancelled</c> or a refusal's code.</param>
/// <param name="Hook">On <c>interrupted</c>, the hook that broke.</param>
internal sealed record TurnFailed(string Code, string Message, HookBreak? Hook = null) : TurnOver;
