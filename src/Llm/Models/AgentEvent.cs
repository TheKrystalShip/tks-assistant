using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>The stages of reducing a request to the window, as <see cref="AgentEventKind.Compacting"/> names them.</summary>
public static class CompactionStage
{
    /// <summary>Old tool outputs are replaced with a placeholder.</summary>
    public const string Clearing = "clearing";

    /// <summary>The history is being folded into a checkpoint summary by a model call.</summary>
    public const string Summarizing = "summarizing";
}

/// <summary>The kind of event emitted while streaming an agent turn.</summary>
public enum AgentEventKind
{
    /// <summary>An incremental slice of the final assistant reply text.</summary>
    Token,

    /// <summary>An incremental slice of the model's internal reasoning (thinking) content.</summary>
    Thinking,

    /// <summary>A tool is about to be dispatched; carries its name + arguments.</summary>
    ToolStart,

    /// <summary>A tool finished; carries its name, a summary of the result, and an optional opaque card.</summary>
    ToolResult,

    /// <summary>
    /// The context is being reduced to fit the model's window; <see cref="AgentEvent.Text"/> names the
    /// stage (<see cref="CompactionStage"/>). A summarizing stage is a model call, announced before it
    /// runs so a surface can show the wait.
    /// </summary>
    Compacting,

    /// <summary>
    /// One model request finished; <see cref="AgentEvent.Usage"/> is the backend's token accounting for
    /// it, cached prompt tokens included. A turn has one per request it made, whether the request ended in
    /// a tool round or a reply, and none for a request whose backend reported no usage.
    /// </summary>
    StepEnded,

    /// <summary>
    /// The reply text streamed so far is taken back: the review rejected it and the model is writing it
    /// again. A surface clears what it drew of the reply; the tokens that follow are the reply.
    /// </summary>
    TextReset,

    /// <summary>The turn is complete; <see cref="AgentEvent.Text"/> holds the full final reply.</summary>
    Final,

    /// <summary>The turn failed; <see cref="AgentEvent.ErrorMessage"/> explains why. Terminal.</summary>
    Error,

    /// <summary>
    /// The turn was cut off by a call that got no answer on a profile that interrupts (<see cref="ToolOutput.Interrupts"/>);
    /// <see cref="AgentEvent.ErrorMessage"/> says so. Terminal, and the turn is recorded as interrupted.
    /// </summary>
    Interrupted,

    /// <summary>
    /// A message the person sent while the turn ran was delivered into it; <see cref="AgentEvent.Text"/> is what they
    /// wrote and <see cref="AgentEvent.ToolCallId"/> the id the host held it under.
    /// </summary>
    Steered,

    /// <summary>
    /// A stop gate sent the reply back and the turn goes on: <see cref="AgentEvent.Text"/> names the gate
    /// (<see cref="TurnGates"/>) and <see cref="AgentEvent.Items"/> what it found still open.
    /// </summary>
    Gated,

    /// <summary>
    /// The turn picks up where a restart left it; <see cref="AgentEvent.Count"/> is how many of its calls had answered.
    /// </summary>
    Resumed
}

/// <summary>The stop gates that send a reply back, as <see cref="AgentEventKind.Gated"/> and <see cref="TurnGate"/> name them.</summary>
public static class TurnGates
{
    /// <summary>The todo list still had items pending or in progress.</summary>
    public const string Todo = "todo";
}

/// <summary>
/// A single event from <c>ILlmAgent.RunStreamAsync</c>. The streaming analogue of the buffered
/// <c>Result&lt;string&gt;</c>: tokens arrive as they generate; each tool round surfaces as one
/// <see cref="AgentEventKind.ToolStart"/> per call (before dispatch) then one
/// <see cref="AgentEventKind.ToolResult"/> per call (after); the stream ends with exactly one
/// <see cref="AgentEventKind.Final"/> or <see cref="AgentEventKind.Error"/>.
/// </summary>
public sealed record AgentEvent(
    AgentEventKind Kind,
    string? Text = null,
    string? ErrorMessage = null,
    Tool? ToolName = null,
    JsonElement? ToolArguments = null,
    string? ToolSummary = null,
    LlmUsage? Usage = null,
    string? ToolCallId = null,
    JsonElement? ToolData = null,
    long TurnId = 0,
    bool ToolIsError = false,
    long ToolDurationMs = 0,
    PendingConfirmation? ToolPending = null,
    string? ToolTitle = null,
    string? ToolKind = null,
    string? ToolOutcome = null,
    bool ToolAllowedHere = false,
    IReadOnlyList<string>? Items = null,
    int Count = 0,
    TurnOutcome Outcome = TurnOutcome.Ok)
{
    /// <summary>On <see cref="AgentEventKind.ToolResult"/>, whether the call was refused on a rule and did not fail.</summary>
    public bool ToolRefused { get; init; }

    /// <summary>On <see cref="AgentEventKind.Interrupted"/>, the hook that broke and stopped the turn; null for any other cause.</summary>
    public Hooks.HookFault? Hook { get; init; }

    /// <summary>
    /// On <see cref="AgentEventKind.Final"/>, which limit ended the turn before the model was done: one of
    /// <see cref="TurnLimits"/>. Null on a turn the model ended itself. A turn the loop guard closed has it whatever its
    /// <see cref="Outcome"/>, since the model answers once more there with its tools disabled.
    /// </summary>
    public string? Limit { get; init; }

    /// <summary>
    /// On <see cref="AgentEventKind.Final"/> with <see cref="TurnLimits.Steps"/>: how many model requests the turn made, those
    /// before a restart it was resumed after among them.
    /// </summary>
    public int? Steps { get; init; }

    /// <summary>The hook that stopped the call or took the reply back, as it is recorded; null when none did.</summary>
    public HookRun? StoppedBy { get; init; }

    public static AgentEvent StepEnded(LlmUsage usage) => new(AgentEventKind.StepEnded, Usage: usage);
    public static AgentEvent Token(string delta) => new(AgentEventKind.Token, Text: delta);
    public static AgentEvent TextReset(HookRun? by = null) => new(AgentEventKind.TextReset) { StoppedBy = by };

    public static AgentEvent Steered(SteerInput steer) => new(AgentEventKind.Steered, Text: steer.Text, ToolCallId: steer.Id);
    public static AgentEvent Thinking(string delta) => new(AgentEventKind.Thinking, Text: delta);
    public static AgentEvent Compacting(string stage) => new(AgentEventKind.Compacting, Text: stage);
    // `title` is the call as a surface names it (the tool's title pattern filled from `arguments`) and
    // `kind` the tool's class; either is null when the tool declares none.
    public static AgentEvent ToolStart(
        Tool tool, JsonElement arguments, string? id = null, string? title = null, string? kind = null) =>
        new(AgentEventKind.ToolStart, ToolName: tool, ToolArguments: arguments, ToolCallId: id,
            ToolTitle: title, ToolKind: kind);
    // `data` is the dispatcher's optional surface-facing card (ToolOutput.Data), raw JSON carried untouched.
    // `isError` marks a call that failed or was not run (ToolOutput.IsError). `durationMs` is how long the
    // dispatch took; 0 for a call that was refused without running. `pending`
    // is the change the call made that the person may undo (ToolOutput.Pending). `outcome` is the
    // line a surface shows beside the call (ToolOutput.Outcome). `arguments` are the arguments the call was
    // made with.
    public static AgentEvent ToolResult(
        Tool tool, string summary, string? id = null, JsonElement? data = null, bool isError = false,
        long durationMs = 0, PendingConfirmation? pending = null, string? outcome = null,
        JsonElement? arguments = null, bool allowedHere = false) =>
        new(AgentEventKind.ToolResult, ToolName: tool, ToolArguments: arguments, ToolSummary: summary, ToolCallId: id, ToolData: data,
            ToolIsError: isError, ToolDurationMs: durationMs, ToolPending: pending,
            ToolOutcome: outcome, ToolAllowedHere: allowedHere);

    /// <summary>
    /// The terminal success event: the full reply, the producing call's token usage (if any), and the
    /// id the turn was stored under. That id is what lets a surface act on the answer it just received
    /// — rating it, linking to it — instead of inferring which turn "the last one" was; it is <c>0</c>
    /// when the turn could not be persisted, which a surface reads as "not addressable".
    /// </summary>
    public static AgentEvent Final(
        string text, LlmUsage? usage = null, long turnId = 0, TurnOutcome outcome = TurnOutcome.Ok, string? limit = null,
        int? steps = null) =>
        new(AgentEventKind.Final, Text: text, Usage: usage, TurnId: turnId, Outcome: outcome) { Limit = limit, Steps = steps };

    /// <summary>A stop gate sent the reply back over what is still <paramref name="open"/>.</summary>
    public static AgentEvent Gated(string gate, IReadOnlyList<string> open) => new(AgentEventKind.Gated, Text: gate, Items: open);

    /// <summary>The turn picks up after a restart, <paramref name="after"/> of its calls answered.</summary>
    public static AgentEvent Resumed(int after) => new(AgentEventKind.Resumed, Count: after);
    public static AgentEvent Error(string error) => new(AgentEventKind.Error, ErrorMessage: error);

    /// <summary>The turn was interrupted; <paramref name="message"/> says why.</summary>
    public static AgentEvent Interrupted(string message) => new(AgentEventKind.Interrupted, ErrorMessage: message);

    /// <summary>A hook broke, so the turn is interrupted (<see cref="Hook"/>).</summary>
    public static AgentEvent HookBroke(Hooks.HookFault fault) =>
        new(AgentEventKind.Interrupted, ErrorMessage: Hooks.HookText.Broken(fault)) { Hook = fault };
}
