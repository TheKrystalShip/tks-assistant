namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Tuning knobs for the agent loop. These are generic loop-safety concerns, not
/// application policy (caps/authorization live in the host's per-turn gate).
/// </summary>
public class LlmAgentOptions
{
    public const string Section = "LlmAgent";

    /// <summary>
    /// Safety cap on model↔tool round-trips within a single user turn. It exists to stop a runaway
    /// loop, not to ration work: a turn that is still calling tools is still working, and cutting it
    /// off mid-task spends everything already done and returns nothing. Set it well above what a
    /// direct trajectory costs, so only a genuine loop reaches it.
    /// </summary>
    public int MaxIterations { get; set; } = 25;

    /// <summary>
    /// Tool outputs are cut to this many characters, at a line break, before being fed back to the
    /// model, to protect the context window. A tool whose definition sets
    /// <see cref="Models.LlmToolDefinition.ResultLimit"/> uses that instead.
    /// </summary>
    public int MaxToolOutputChars { get; set; } = 1500;

    /// <summary>
    /// What the model is told when the turn reaches <see cref="MaxIterations"/>. The loop then runs one
    /// more step with no tools offered, and that step's text is the reply.
    /// </summary>
    public string IterationLimitNote { get; set; } =
        "The step limit for this turn is reached, so no more tools are available. Answer now with what you "
        + "have: say what you found and done, and what is still missing.";

    /// <summary>
    /// How many results of one tool, in a row, may fail or be refused before the turn goes to its closing
    /// step: no tools on offer, and a note telling the model to say what went wrong. Whatever the
    /// arguments were. A success, or the result of any other tool, starts the count again. Zero turns the
    /// guard off. The turn is recorded as <see cref="Models.TurnOutcome.CapHit"/>, since a guard rather than
    /// the model ended it.
    /// </summary>
    public int RepeatedFailureLimit { get; set; } = 3;

    /// <summary>
    /// What the model is told at the closing step after <see cref="RepeatedFailureLimit"/> failures, or
    /// after a call refused for its input is sent again unchanged; <c>{tool}</c> is the tool that kept
    /// failing and <c>{error}</c> its last answer.
    /// </summary>
    public string RepeatedFailureNote { get; set; } =
        "The {tool} tool has failed several times in a row, so no more tools are available. Its last answer "
        + "was:\n{error}\nTell the person what went wrong and what they could do about it, in plain words. When "
        + "that answer says the input did not satisfy the tool's schema, the request was never made and the "
        + "fault is in how you called it, so waiting will not fix it: say you could not make the request, "
        + "and do not suggest trying again later. Do not say it worked, and do not repeat figures or names it "
        + "did not return.";

    /// <summary>
    /// Reply returned when the closing step after <see cref="RepeatedFailureLimit"/> failures also produces
    /// no text; <c>{tool}</c> is the tool that kept failing.
    /// </summary>
    public string RepeatedFailureReply { get; set; } =
        "I couldn't get that to work: the {tool} step kept failing. Could you rephrase, or try again later?";

    /// <summary>
    /// Reply returned when the loop hits <see cref="MaxIterations"/> and the final step, taken without
    /// tools, also produces no text.
    /// </summary>
    public string IterationLimitReply { get; set; } =
        "I wasn't able to finish that after a few steps — could you rephrase or break it down?";

    /// <summary>
    /// What the model is told, once a turn, when it writes nothing right after tool results. It reads as
    /// the harness's (<c>&lt;reply-review&gt;</c>), never as the person.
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
}
