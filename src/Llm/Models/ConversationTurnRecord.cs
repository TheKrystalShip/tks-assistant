using System.Text.Json;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// How a recorded turn ended. <see cref="Ok"/> reached a final reply; <see cref="Error"/> failed in
/// the backend; <see cref="CapHit"/> was ended by a guard rather than the model (the step limit or the loop guard);
/// <see cref="Cancelled"/> was abandoned mid-turn (e.g. Ctrl-C / client disconnect);
/// <see cref="Empty"/> ran to completion but produced no answer;
/// <see cref="Interrupted"/> was cut off after it had written steps and ended when the next message of the
/// conversation arrived; <see cref="Unfinished"/> is a turn that has steps and no end yet: it is read as
/// such and is never written.
/// <para>
/// <see cref="Empty"/> is separate from <see cref="Ok"/> because a turn that answers nothing is not a
/// success, and separate from <see cref="Error"/> because nothing failed — the backend returned
/// normally, having written no reply. It is the shape a runaway generation takes: the model spends
/// the whole context and stops mid-sentence, leaving empty content. Recorded as <see cref="Ok"/> it
/// is invisible, and the surface delivers an empty string, which a person experiences as being
/// ignored rather than as a failure.
/// </para>
/// </summary>
public enum TurnOutcome
{
    Ok,
    Error,
    CapHit,
    Cancelled,
    Empty,
    Interrupted,
    Unfinished
}

/// <summary>
/// One tool invocation within a turn. The fields mirror the assistant's §5·a <c>tool.start</c> +
/// <c>tool.result</c> wire events so a surface can re-scaffold the call visually from history without a
/// second schema: the tool the model picked (<see cref="Name"/>), the <see cref="Arguments"/> it passed,
/// the model-facing <see cref="Summary"/> string (the <b>raw, pre-truncation</b> output), and the
/// optional structured <see cref="Card"/> (the §5·a <c>tool.result.result</c> card — present only for
/// tools that emit one, e.g. <c>run_health_check</c>; <c>null</c> otherwise). <see cref="Arguments"/> and
/// <see cref="Card"/> are raw JSON, stored and read back as they were handed over.
/// <see cref="DurationMs"/> is analysis-only (the §5·a projection omits it). A refused call carries the
/// refusal string as its <see cref="Summary"/> with a zero duration (it never reached the dispatcher).
/// <see cref="IsError"/> is set when the call failed or the loop declined to run it (an unknown tool,
/// input the schema rejects, a call repeated too often).
/// <see cref="Pending"/> is the change the call made that the person may undo; it carries how the change
/// ended once the host said so. <see cref="Permission"/> is what the call asked the person and how they answered.
/// <see cref="Title"/>, <see cref="Kind"/> and <see cref="Outcome"/> are what a surface shows of the call
/// (<see cref="LlmToolDefinition.Title"/> filled from the arguments, the tool's class, and
/// <see cref="ToolOutput.Outcome"/>); null when the tool gave none.
/// <see cref="Question"/> marks a call that asked the person on behalf of its tool, or delivered their
/// answers to it.
/// <see cref="CallId"/> is the id the model read the call under, which a later call may bear again once a checkpoint folded this one, and what
/// the path of its result under <c>/conversation/results</c> names it by. <see cref="Read"/> is the text the model read of the result, when it differs
/// from <see cref="Summary"/> (cut to <see cref="ResultLimit"/>, or carrying the loop guard's notes); a later turn
/// replays it as read. <see cref="Round"/> is the index of the model response that made the call among the turn's
/// responses, so a later turn replays each response with its own calls; null on a call recorded without it, which
/// replays as a response of its own. <see cref="Bridge"/> is the arguments of the <c>tool_call</c> the model made the call
/// through (<see cref="Agent.ToolBridge"/>), which a later turn replays in its place; null on a call made directly.
/// </summary>
public sealed record RecordedToolCall(
    Tool Name,
    JsonElement Arguments,
    string Summary,
    long DurationMs,
    JsonElement? Card = null,
    bool IsError = false,
    PendingConfirmation? Pending = null,
    string? Title = null,
    string? Kind = null,
    string? Outcome = null,
    ToolQuestion? Question = null,
    string? CallId = null,
    string? Read = null,
    int? ResultLimit = null,
    ToolPermission? Permission = null,
    int? Round = null,
    JsonElement? Bridge = null)
{
    /// <summary>The skill loaded for the call, which <see cref="Read"/> ends with; null for most calls.</summary>
    public LoadedSkill? Skill { get; init; }

    /// <summary>Whether the call was refused on a rule and did not fail (<see cref="ToolOutput.Refused"/>).</summary>
    public bool Refused { get; init; }
}

/// <summary>
/// The canonical, append-only record of one completed model↔tool turn — the per-turn <i>delta</i>
/// (this turn's content only, never a cumulative snapshot): the user prompt, the model's thinking,
/// this turn's tool trajectory, and the final reply, plus the metadata needed to replay and to
/// compare turns over time (system-prompt hash, iteration count, token usage, outcome). It is BOTH
/// the conversation history (a <see cref="ConversationEntry"/> of kind <see cref="ConversationEntryKind.Turn"/>
/// in the store) AND the self-improvement record — one canon log, captured at the agent loop (the one
/// place the whole picture coexists). Reconstruct a whole conversation by replaying entries for a
/// <see cref="ConversationId"/> in order; what the model replays of it is
/// <see cref="ModelContextProjection"/>'s projection: the prompt with its attachments, the shape of the
/// tool trajectory and the final reply.
/// </summary>
public sealed record ConversationTurnRecord
{
    /// <summary>The opaque, surface-prefixed conversation id (e.g. <c>cli:…</c>, <c>web:…</c>).</summary>
    public required string ConversationId { get; init; }

    /// <summary>
    /// The display name of the user this turn belongs to, as the host knew it when the turn ran.
    /// The conversation id carries only an opaque user segment (a Discord snowflake on the web
    /// surface), so this is the sole place a human-readable name is recorded. <c>null</c> for a turn
    /// whose host supplied none — a reader shows the raw id then, never a name inferred from it.
    /// </summary>
    public string? UserDisplay { get; init; }

    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset CompletedAt { get; init; }

    /// <summary>The user's prompt, verbatim.</summary>
    public required string UserPrompt { get; init; }

    /// <summary>
    /// What followed <see cref="UserPrompt"/> in the message the model was sent: the turn's reminder block (the clock, the
    /// voice style, what the person decided since). The turn replays with it as the model read it, so the next turn's
    /// request goes on from what the backend computed for this one; a surface shows <see cref="UserPrompt"/> alone. On a
    /// turn with no prompt of its own (a continuation) it was a message of its own and replays as one. Null when
    /// nothing followed the prompt.
    /// </summary>
    public string? Reminder { get; init; }

    /// <summary>The saved entries the host put beside <see cref="UserPrompt"/>, best match first; null when none.</summary>
    public IReadOnlyList<MemoryUseRecord>? Memories { get; init; }

    /// <summary>The turns of past conversations the host put beside <see cref="UserPrompt"/>, best first; null when none.</summary>
    public IReadOnlyList<PastTurnRecord>? PastFound { get; init; }

    /// <summary>The turns of past conversations <see cref="Final"/> drew on, best first; null when it drew on none.</summary>
    public IReadOnlyList<PastTurnRecord>? Past { get; init; }

    /// <summary>
    /// The files the person attached to <see cref="UserPrompt"/>, in the order they attached them; null
    /// when they attached none. What they are, not their bytes, which the attachment store keeps: a replay
    /// reads them from there and shows them to the model as the turn did.
    /// </summary>
    public IReadOnlyList<TurnAttachment>? Attachments { get; init; }

    /// <summary>
    /// A short, stable hash of the system prompt that drove this turn. Lets analysis bucket turns
    /// "before vs after" a prompt change without storing the (large, repeated) prompt every line.
    /// </summary>
    public required string SystemPromptHash { get; init; }

    /// <summary>The ordered tool trajectory for this turn (empty for a pure-prose turn).</summary>
    public required IReadOnlyList<RecordedToolCall> Tools { get; init; }

    /// <summary>Number of model↔tool round-trips the loop ran for this turn.</summary>
    public required int Iterations { get; init; }

    public required TurnOutcome Outcome { get; init; }

    /// <summary>Whether the "think" mode was enabled for this turn (the per-turn reasoning toggle).</summary>
    public required bool Think { get; init; }

    /// <summary>
    /// The model's internal reasoning text for this turn, when <see cref="Think"/> was on and the
    /// backend streamed it (the streaming path). <c>null</c> when thinking was off or unavailable
    /// (e.g. the buffered path). Captured for analysis; never replayed into the model's context.
    /// </summary>
    public string? Thinking { get; init; }

    /// <summary>The final assistant reply; <c>null</c> for an error/cancelled turn with no reply.</summary>
    public string? Final { get; init; }

    /// <summary>Per-turn context occupancy (prompt/response/window tokens), when the backend reported it.</summary>
    public LlmUsage? Usage { get; init; }

    /// <summary>The failure message for an <see cref="TurnOutcome.Error"/> turn.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// The key the turn's step entries carry, set on a turn that wrote steps as it ran
    /// (<see cref="TurnStep"/>, <see cref="TurnResult"/>). An end record whose <see cref="Tools"/> is empty
    /// and whose key names steps holds the calls and the reasoning those steps recorded; the store puts
    /// them back when it reads the turn, so a reader sees one record. Null for a turn that wrote none.
    /// </summary>
    public string? TurnKey { get; init; }

    /// <summary>
    /// The turn this one continues, by its <see cref="TurnKey"/>: a continuation carries no prompt of its own and picks
    /// up after that turn. Null on a turn that is not a continuation.
    /// </summary>
    public string? Continues { get; init; }

    /// <summary>
    /// The message id the turn was started with, as its plugin's request named it (<c>TurnRequest.MessageId</c>). A
    /// resumed turn carries the id of the request that started it; a continuation carries its own request's. Null on a
    /// turn no plugin request started, such as an image the harness generated from a form.
    /// </summary>
    public string? MessageId { get; init; }

    /// <summary>
    /// The messages the person steered into the turn while it ran (<see cref="TurnSteer"/>), in the order they were
    /// delivered; null on a turn that took none. A turn whose steps are written holds them in its steps, and the store
    /// puts them back here when it reads the turn.
    /// </summary>
    public IReadOnlyList<TurnSteer>? Steers { get; init; }

    /// <summary>The times a stop gate sent the reply back (<see cref="TurnGate"/>), in order; null when none did.</summary>
    public IReadOnlyList<TurnGate>? Gates { get; init; }

    /// <summary>What the turn's hooks answered (<see cref="HookRun"/>), in order; null when none had anything to say.</summary>
    public IReadOnlyList<HookRun>? Hooks { get; init; }

    /// <summary>When the turn picked up after a restart (<see cref="TurnResume"/>); null when it ran through.</summary>
    public IReadOnlyList<TurnResume>? Resumes { get; init; }

    /// <summary>True on a turn nobody started, which ran unattended; null on a turn a person started.</summary>
    public bool? Unattended { get; init; }

    /// <summary>What started the turn when it was not the person (<see cref="TurnSource"/>); null on a person's message.</summary>
    public TurnSource? Source { get; init; }
}

/// <summary>What started a turn that no person's message started.</summary>
/// <param name="Kind">What kind of thing it was: <c>monitor</c>, <c>subagent</c>, <c>subagent-report</c>, <c>shell</c>, <c>work</c>.</param>
/// <param name="Id">Its id in the conversation: the monitor's.</param>
/// <param name="Title">Its name as a person reads it: the monitor's description, or the titles of <paramref name="Reports"/>.</param>
/// <param name="Told">What the person wrote to the sub-agent, on a record that holds its one report in its own fields.</param>
/// <param name="Text">On a sub-agent's task, its prompt; on a record that holds its one report in its own fields, the report's text.</param>
/// <param name="Reports">The reports that started the turn, oldest first; null on every other source.</param>
/// <param name="Times">How many times a monitor fired, on a wake that tells more than one; null on every other source.</param>
/// <param name="Unread">How many of those the wake only counted; null when it quoted them all.</param>
public sealed record TurnSource(
    string Kind, string Id, string Title, IReadOnlyList<string>? Told = null, string? Text = null,
    IReadOnlyList<TurnReport>? Reports = null, int? Times = null, int? Unread = null);

/// <summary>A report that started a turn: a sub-agent's, or the end of a command that ran in the background.</summary>
/// <param name="Id">The sub-agent's conversation id, or the command's id.</param>
/// <param name="Title">The sub-agent's description, or the command on one line.</param>
/// <param name="State">How a sub-agent's run ended, as a surface names it; null on a command's.</param>
/// <param name="Limit">Which limit ended a run that was cut short: one of <see cref="TurnLimits"/>.</param>
/// <param name="Text">What the sub-agent wrote, or how the command ended and its output.</param>
/// <param name="Reason">Why the sub-agent failed.</param>
/// <param name="Told">What the person wrote to the sub-agent since its last report.</param>
/// <param name="Steps">How many steps a run took that the step limit ended.</param>
public sealed record TurnReport(
    string Id, string Title, string? State, string? Limit, string? Text, string? Reason, IReadOnlyList<string>? Told, int? Steps = null);

/// <summary>The limits that end a turn before its work is done.</summary>
public static class TurnLimits
{
    /// <summary>The turn took the most steps it may take.</summary>
    public const string Steps = "steps";

    /// <summary>The loop guard ended the turn: the model went on repeating itself.</summary>
    public const string LoopGuard = "loop-guard";
}

/// <summary>
/// A stop gate that sent the reply back and kept the turn going: <see cref="Gate"/> is one of <see cref="TurnGates"/>,
/// <see cref="Open"/> what it found still open (the todo items' text), and <see cref="After"/> how many of the turn's calls
/// had answered then.
/// </summary>
public sealed record TurnGate(string Gate, IReadOnlyList<string> Open, int After, DateTimeOffset At);

/// <summary>The turn picked up after a restart, <see cref="After"/> of its calls answered.</summary>
public sealed record TurnResume(int After, DateTimeOffset At);

/// <summary>
/// A message the person sent while the turn ran, delivered into it before its next model call (Hermes's steer).
/// <see cref="After"/> is how many of the turn's calls had answered when it was delivered, which places it among the
/// turn's <see cref="ConversationTurnRecord.Tools"/>. <see cref="ReplyAt"/> is set on a steer taken while the reply was
/// written: how many characters of the turn's <see cref="ConversationTurnRecord.Final"/> stood before it, the rest of the
/// reply answering it.
/// </summary>
public sealed record TurnSteer(string Text, string? MessageId, DateTimeOffset At, int After, int? ReplyAt = null);

/// <summary>
/// A model response that called tools, written to the conversation when it happens, under the turn's key.
/// The calls are the repaired ones the loop dispatched, with the ids the model read them by.
/// <see cref="Thinking"/> is the reasoning written since the previous step. A step that carries a
/// <see cref="Steer"/> is the person's message delivered into the turn, and has no calls.
/// </summary>
public sealed record TurnStep(
    string TurnKey, string ConversationId, DateTimeOffset At, IReadOnlyList<LlmToolCall> Calls, string? Thinking = null,
    TurnSteer? Steer = null);

/// <summary>One tool call's recorded result, written when the call's round has answered, under the turn's key.</summary>
public sealed record TurnResult(string TurnKey, string ConversationId, DateTimeOffset At, RecordedToolCall Call);

/// <summary>One round of an unfinished turn: the calls a response made and the results recorded for them.</summary>
/// <param name="Calls">The calls of the response, in order.</param>
/// <param name="Results">The results recorded for them; a call with no entry here did not answer before the turn stopped.</param>
/// <param name="Thinking">The reasoning written with the response.</param>
/// <param name="Steer">The person's message delivered at this point of the turn; a round that carries one has no calls.</param>
public sealed record TurnRound(
    IReadOnlyList<LlmToolCall> Calls, IReadOnlyList<RecordedToolCall> Results, string? Thinking, TurnSteer? Steer = null);

/// <summary>A conversation whose newest turn is unfinished and this harness's to resume, named by its store key.</summary>
public sealed record UnfinishedConversation(string ConversationId, string TurnKey, string? MessageId, string? UserDisplay, DateTimeOffset StartedAt);

/// <summary>
/// A turn that has steps and no end: its prompt and attachments, the rounds it finished and the one it was in.
/// </summary>
/// <param name="TurnKey">The key its entries carry.</param>
/// <param name="Entry">The turn as a history reads it: <see cref="TurnOutcome.Unfinished"/>, no reply, the calls and results so far.</param>
/// <param name="Rounds">The rounds in order.</param>
/// <param name="Attachments">The prompt's attachments, with their bytes, in the order attached.</param>
public sealed record UnfinishedTurn(
    string TurnKey, ConversationEntry Entry, IReadOnlyList<TurnRound> Rounds, IReadOnlyList<StoredAttachment> Attachments);
