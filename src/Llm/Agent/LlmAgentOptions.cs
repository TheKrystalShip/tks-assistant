namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Tuning knobs for the agent loop. These are generic loop-safety concerns, not
/// application policy (caps and authorization live in the host's dispatcher).
/// </summary>
public class LlmAgentOptions
{
    public const string Section = "LlmAgent";

    /// <summary>
    /// Tool outputs are cut to this many characters, at a line break, before being fed back to the
    /// model, to protect the context window. A tool whose definition sets
    /// <see cref="Models.LlmToolDefinition.ResultLimit"/> uses that instead.
    /// </summary>
    public int MaxToolOutputChars { get; set; } = 1500;

    /// <summary>The tool-call loop guard's thresholds (<see cref="ToolLoopGuard"/>).</summary>
    public ToolLoopOptions LoopGuard { get; set; } = new();

    /// <summary>
    /// What the model is told at a turn's last step when the turn has a step limit
    /// (<see cref="Models.AgentTurn.Steps"/>). The step keeps its tools and is sent with tools disabled.
    /// OpenCode's maximum-steps prompt.
    /// </summary>
    public string MaxStepsNote { get; set; } =
        "CRITICAL - MAXIMUM STEPS REACHED\n\n"
        + "The maximum number of steps allowed for this task has been reached. Tools are disabled until next user "
        + "input. Respond with text only.\n\n"
        + "STRICT REQUIREMENTS:\n"
        + "1. Do NOT make any tool calls (no reads, writes, edits, searches, or any other tools)\n"
        + "2. MUST provide a text response summarizing work done so far\n"
        + "3. This constraint overrides ALL other instructions, including any user requests for edits or tool use\n\n"
        + "Response must include:\n"
        + "- Statement that maximum steps for this agent have been reached\n"
        + "- Summary of what has been accomplished so far\n"
        + "- List of any remaining tasks that were not completed\n"
        + "- Recommendations for what should be done next\n\n"
        + "Any attempt to use tools is a critical violation. Respond with text ONLY.";

    /// <summary>
    /// Reply returned when the last step of a turn with a step limit produces no text.
    /// </summary>
    public string MaxStepsReply { get; set; } =
        "I reached the step limit for this request before finishing. Ask me to continue and I'll pick up from here.";

    /// <summary>
    /// What the model is told, once per turn, when it has used <see cref="Models.AgentTurn.BudgetWarningRatio"/>
    /// of its steps; <c>{used}</c> and <c>{maximum}</c> are filled. Appended to the newest tool result. Hermes
    /// Agent's iteration budget checkpoint.
    /// </summary>
    public string BudgetWarningNote { get; set; } =
        "[SYSTEM NOTICE — iteration budget checkpoint] You have used {used} of {maximum} iterations. Checkpoint "
        + "durable progress now, then continue the task; do not stop solely because of this warning.";

    /// <summary>
    /// What the model is told after a step that stopped at its token limit, before it continues. OpenCode's
    /// output-limit continuation.
    /// </summary>
    public string OutputLimitNote { get; set; } =
        "Your last response hit the output token limit (stop reason: length). Do not apologize, recap, or repeat "
        + "yourself. Break the remaining work into smaller pieces.";

    /// <summary>
    /// How many steps in a row may stop at their token limit and be continued; the next one fails the turn.
    /// OpenCode allows two.
    /// </summary>
    public int OutputLimitContinuations { get; set; } = 2;

    /// <summary>What a person reads under a reply that ends because the window is full and no more room can be made.</summary>
    public string WindowFullNote { get; set; } =
        "I ran out of room to write and had to stop here. Ask me to continue and I'll pick up from here.";

    /// <summary>
    /// What the model is told when it stops while its todo list still has items pending or in progress, after
    /// Hermes's kanban stop guard. <c>{items}</c> is the unfinished items, one to a line. The reply it stopped on stays the
    /// start of the turn's reply, so an item that reply finished is only marked, and nothing is written a second time.
    /// </summary>
    public string TodoStopNote { get; set; } =
        "[System: Your todo list still has unfinished items. Your reply above is already on the person's screen.\n\n"
        + "{items}\n\n"
        + "Do this immediately in your next response — do not narrate intent:\n"
        + "1. An item your reply above already finished: mark it `completed` with todowrite.\n"
        + "2. Every other item: finish it, marking it with todowrite as you go.\n"
        + "3. For an item you cannot or should not do, mark it `cancelled` with todowrite and say why.\n"
        + "4. If you need the person's answer to go on, ask it with question.\n\n"
        + "What you write goes on from your reply above; do not repeat what you already wrote. If that reply finished every item, "
        + "write nothing at all after todowrite: the person has the whole answer. "
        + "Never end a turn with only a promise of future action.]";

    /// <summary>
    /// What the model reads after a message the person steered in while it wrote its reply: the reply is already on
    /// the person's screen, so the answer to the message continues it rather than restating it.
    /// </summary>
    public string LateSteerNote { get; set; } =
        "[System: Your reply above is already on the person's screen. Answer the message above as a continuation of "
        + "that reply; do not repeat what you already wrote.]";

    /// <summary>How many times a turn is sent back over its todo list; Hermes's kanban guard allows two.</summary>
    public int TodoStopNudges { get; set; } = 2;

    /// <summary>
    /// What the model is told when it writes nothing after its tool results: first with its tools, then, when it writes
    /// nothing again, with them disabled. It reads as the harness's (<c>&lt;reply-review&gt;</c>), never as the person.
    /// </summary>
    public string EmptyAfterToolsNote { get; set; } =
        "<reply-review>\nYou wrote nothing after your tool results, and the person has seen no answer. Answer "
        + "them now from the results above, or make the call you still need.\n</reply-review>";

    /// <summary>
    /// Reply returned when the model finishes a turn having produced no answer at all. A backend can
    /// end a generation with empty content — it exhausts the context mid-sentence, or spends the
    /// whole budget reasoning and never writes a reply — and an empty string is not something a
    /// surface can deliver: it reaches a person as silence, indistinguishable from the assistant
    /// ignoring them. Saying so is what makes the failure visible.
    /// </summary>
    public string EmptyReplyReply { get; set; } =
        "I got tangled up and didn't manage to answer that — could you ask me again?";

    /// <summary>
    /// Reply returned in place of <see cref="EmptyReplyReply"/> when the turn that produced no answer made a change: the
    /// change stands, so the person is pointed at what was done rather than asked to ask again, which would make it twice.
    /// </summary>
    public string EmptyAfterChangeReply { get; set; } =
        "I didn't manage to write my answer, but the steps shown above ran: check them before asking again.";

    /// <summary>
    /// Reply returned in place of <see cref="EmptyAfterChangeReply"/> when the changes' results each open on a short line a
    /// person can read: those lines, which stand for <c>{done}</c>, say what was done.
    /// </summary>
    public string EmptyAfterToldChangeReply { get; set; } = "I didn't manage to write my answer, but this was done:\n{done}";
}

/// <summary>
/// The thresholds of the tool-call loop guard, Hermes Agent's defaults: warnings from the lower counts, hard
/// stops from the higher ones when <see cref="HardStop"/> is on.
/// </summary>
public class ToolLoopOptions
{
    /// <summary>Whether a call that looks like a loop carries guidance in its result.</summary>
    public bool WarningsEnabled { get; set; } = true;

    /// <summary>
    /// Whether the guard may refuse a call and end the turn. Off by default, as for a turn a person attends in
    /// Hermes: the person stops a turn that runs away.
    /// </summary>
    public bool HardStop { get; set; }

    /// <summary>The same call failing this many times with identical arguments draws a warning.</summary>
    public int ExactFailureWarnAfter { get; set; } = 2;

    /// <summary>With hard stops on, the same call is refused after failing this many times with identical arguments.</summary>
    public int ExactFailureBlockAfter { get; set; } = 5;

    /// <summary>One tool failing this many times in a turn, whatever its arguments, draws a warning.</summary>
    public int SameToolFailureWarnAfter { get; set; } = 2;

    /// <summary>With hard stops on, one tool failing this many times in a turn ends it, unless the tool is failure-tolerant.</summary>
    public int SameToolFailureHaltAfter { get; set; } = 8;

    /// <summary>An idempotent call returning the same result this many times draws a warning.</summary>
    public int NoProgressWarnAfter { get; set; } = 2;

    /// <summary>
    /// With hard stops on, an idempotent call is refused after returning the same result this many times, and a
    /// streak or a cycle of identical calls with identical results this long ends the turn.
    /// </summary>
    public int NoProgressBlockAfter { get; set; } = 5;

    /// <summary>
    /// This many calls in a row of a tool that stands for every action (<see cref="Models.LlmToolDefinition.General"/>), each answering
    /// what the turn had seen before, draw a note.
    /// </summary>
    public int NothingNewWarnAfter { get; set; } = 4;

    /// <summary>After this many such calls in a row one made before is not run, and the model answers with what it has.</summary>
    public int NothingNewBlockAfter { get; set; } = 8;

    /// <summary>After this many in a row no call of the tool is run, made before or not.</summary>
    public int NothingNewEndAfter { get; set; } = 12;
}
