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
    /// Reply returned when the loop hits <see cref="MaxIterations"/> and the final step, taken without
    /// tools, also produces no text.
    /// </summary>
    public string IterationLimitReply { get; set; } =
        "I wasn't able to finish that after a few steps — could you rephrase or break it down?";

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
