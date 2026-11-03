using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The person's answers to a question a plugin's tool put, on their way back to that tool: the tool's
/// answer handler is called with them and with what the tool kept when it asked.
/// </summary>
/// <param name="CallId">The id of the call that delivers them.</param>
/// <param name="Payload">What the tool attached to its question.</param>
/// <param name="Answers">The answers, as the request carried them.</param>
internal sealed record ToolResume(string CallId, JsonElement? Payload, IReadOnlyList<QuestionAnswer> Answers)
{
    /// <summary>
    /// The call of the conversation's latest turn that put a question for its tool, when that turn is
    /// still the latest: a question waits only for the person's next message. When a round asked
    /// several, the first stands.
    /// </summary>
    public static RecordedToolCall? PendingIn(IReadOnlyList<ConversationTurnRecord> replayed) =>
        replayed.Count == 0
            ? null
            : replayed[^1].Tools.FirstOrDefault(t => t.Question is { Asks: true });

    /// <summary>
    /// What a turn tells the model when the person wrote something else and left the tool's question
    /// unanswered.
    /// </summary>
    public static string LapsedNote(RecordedToolCall asked) =>
        $"The questions you put through the {asked.Name.Name} tool were not answered: the person wrote something else. "
        + "Nothing was done by that call.";
}
