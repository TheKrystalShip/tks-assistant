using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Projects a stored <see cref="ConversationTurnRecord"/> into the messages the model replays for it.
/// One implementation for every <see cref="Interfaces.IConversationStore"/>, so two stores cannot
/// disagree about what a past turn looked like.
/// <para>
/// A replayed turn keeps the SHAPE of what happened: the prompt, the tool calls the model made, and
/// the reply. The transcript a model reads is also a set of examples it imitates, so a turn that
/// answered "start the server" by calling a tool must replay as a tool call — replayed as prose
/// alone it teaches that the same request is answered by describing the action instead of taking
/// it, and the next reply narrates a staging that never happened.
/// </para>
/// <para>
/// Tool RESULTS are not replayed: each carries a reading of a world that has moved on, and a stale
/// reading presented as current is a fabricated status. Every call replays against
/// <see cref="ReplayedToolResult"/>, which says so and asks for a fresh call, so a follow-up
/// re-queries live data.
/// </para>
/// <para>
/// The exceptions are <see cref="SkillTool"/> and <see cref="QuestionTool"/>: a skill's instructions
/// and the questions put to the person are not readings of anything, and the model must still hold
/// them on the turn after (the person's answers refer to them). Their results replay verbatim, every
/// call of them replays whatever its position in the turn, and they stay in the history for as long
/// as the turn does, which is until a compaction checkpoint folds it.
/// </para>
/// </summary>
public static class ModelContextProjection
{
    /// <summary>
    /// Stands in for a past call's output. The call is what the transcript needs; its result belongs
    /// to the moment it was read.
    /// </summary>
    internal const string ReplayedToolResult =
        "(from an earlier turn — the result is not replayed. Call the tool again for current data.)";

    /// <summary>
    /// The tool that loads a skill's instructions into the conversation. Its results replay verbatim.
    /// </summary>
    public static readonly Tool SkillTool = new("use_skill");

    /// <summary>
    /// The tool that puts questions to the person. Its results replay verbatim, because they hold the
    /// questions the person's next message answers.
    /// </summary>
    public static readonly Tool QuestionTool = new("ask_question");

    /// <summary>Whether a call of <paramref name="tool"/> replays with its result, and whatever its position in the turn.</summary>
    public static bool ReplaysResult(Tool tool) => tool == SkillTool || tool == QuestionTool;

    /// <summary>
    /// How many of a turn's calls replay. The point is the shape of the turn, which the first few
    /// calls carry; a long trajectory would otherwise spend context restating a single past turn.
    /// </summary>
    private const int MaxReplayedCallsPerTurn = 8;

    /// <summary>
    /// The messages a conversation replays: the checkpoint summary behind its lead-in, when there is
    /// one, then every replayed turn. <paramref name="attachment"/> reads an attachment's bytes by id.
    /// </summary>
    public static List<LlmMessage> Replay(
        ConversationReplay replay, bool attributeSpeakers, Func<string, StoredAttachment?>? attachment = null)
    {
        var messages = new List<LlmMessage>();

        // A checkpoint carrying nothing is a reset: no recap line, because a lead-in announcing a
        // summary and then showing none tells the model there was a conversation it cannot see.
        if (!string.IsNullOrWhiteSpace(replay.Summary))
            messages.Add(CheckpointRecap.Message(replay.Summary));

        foreach (var entry in replay.Turns)
            AppendTurn(messages, entry.Turn!, attributeSpeakers, attachment);

        return messages;
    }

    /// <summary>
    /// Appends <paramref name="turn"/>'s messages to <paramref name="messages"/>: the user prompt with
    /// its attachments, this turn's tool calls (each against a placeholder result), then the final reply.
    /// <paramref name="attributeSpeakers"/> labels the prompt with the display name recorded on the
    /// turn, for a conversation several people share. <paramref name="attachment"/> reads an attachment's
    /// bytes; one it cannot read, or every one when it is null, stands as a line naming the file.
    /// </summary>
    public static void AppendTurn(
        List<LlmMessage> messages, ConversationTurnRecord turn, bool attributeSpeakers,
        Func<string, StoredAttachment?>? attachment = null)
    {
        var prompt = attributeSpeakers ? SpeakerAttribution.Compose(turn.UserDisplay, turn.UserPrompt) : turn.UserPrompt;
        if (turn.Attachments is not { Count: > 0 } attached)
        {
            messages.Add(LlmMessage.User(prompt));
        }
        else
        {
            var loaded = new List<StoredAttachment>(attached.Count);
            var unread = new List<string>();
            foreach (var reference in attached)
            {
                if (attachment?.Invoke(reference.Id) is { } stored)
                    loaded.Add(stored);
                else
                    unread.Add(AttachmentMessage.Named(reference));
            }

            messages.Add(AttachmentMessage.User(
                unread.Count == 0 ? prompt : string.Join("\n\n", unread.Append(prompt)), loaded));
        }

        if (turn.Tools.Count > 0)
        {
            var replayed = turn.Tools
                .Where((t, index) => index < MaxReplayedCallsPerTurn || ReplaysResult(t.Name))
                .ToList();
            var calls = replayed.Select(t => new LlmToolCall(t.Name, t.Arguments)).ToList();

            // One assistant turn requesting the calls, then one result message per call — the same
            // pairing the live loop feeds back, which is what makes a replayed turn read as a turn
            // that used tools rather than one that guessed.
            messages.Add(LlmMessage.AssistantToolCalls(calls));
            foreach (var call in replayed)
                messages.Add(LlmMessage.Tool(call.Name, ReplaysResult(call.Name) ? call.Summary : ReplayedToolResult));
        }

        if (!string.IsNullOrWhiteSpace(turn.Final))
            messages.Add(LlmMessage.Assistant(turn.Final!));
    }
}
