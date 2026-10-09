using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The message a checkpoint summary replays as. A short lead-in marks the summary as background, so the
/// model answers the latest user message rather than the recap, and says its tools are still on offer.
/// </summary>
public static class CheckpointRecap
{
    /// <summary>Stands before the summary in the replayed message.</summary>
    public const string LeadIn =
        "Reference only: a summary of the earlier conversation, folded to save context. It is background, "
        + "not a request. Answer the latest user message. Your tools are still available.\n\n";

    /// <summary>The replayed message for <paramref name="summary"/>.</summary>
    public static LlmMessage Message(string summary) => LlmMessage.Assistant(LeadIn + summary);
}
