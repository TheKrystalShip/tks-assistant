using System.Globalization;

using TheKrystalShip.Llm.Backends;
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
/// Every call replays with its result as the model read it, under the id it read it by
/// (<c>decisions/0111-past-tool-results-are-replayed.md</c>): a follow-up works from what was read, and the
/// request of a new turn shares the prefix of the turn before it. Whether a value still holds is the
/// model's to judge; the base prompt has it read again what can change. Room is made by the context
/// fitter, never here; what it took out of a request stays out of the ones after it (<see cref="Clear"/>). A call recorded without the text the model read replays against
/// <see cref="ReplayedToolResult"/>.
/// </para>
/// <para>
/// <see cref="SkillTool"/>, <see cref="QuestionTool"/>, <see cref="GenerateImageTool"/> and
/// <see cref="ViewImageTool"/> hold what is not a reading of anything (a skill's instructions, the questions
/// put to the person, the account of a picture drawn), so the fitter never clears them as results (a skill's
/// instructions give way whole, after them), and a call of them recorded without an id replays its result too. A call that put a question to the person for its tool
/// (<see cref="ToolQuestion.Asks"/>) is held the same way, and says so when the person's next message carried
/// no answers to it.
/// </para>
/// </summary>
public static class ModelContextProjection
{
    /// <summary>Stands in for the output of a past call recorded without the text the model read.</summary>
    internal const string ReplayedToolResult =
        "(from an earlier turn — the result is not replayed. Call the tool again for current data.)";

    /// <summary>
    /// The tool that loads a skill's instructions into the conversation. Its results replay verbatim.
    /// </summary>
    public static readonly Tool SkillTool = new("skill");

    /// <summary>
    /// The tool that puts questions to the person. Its results replay verbatim, because they hold the
    /// questions the person's next message answers.
    /// </summary>
    public static readonly Tool QuestionTool = new("question");

    /// <summary>
    /// The tool that draws a picture. Its result states the job as text (the prompt, the seed, the size)
    /// and names the picture: a record of what was made, not a reading of anything that changes, and what
    /// the model works a follow-up from.
    /// </summary>
    public static readonly Tool GenerateImageTool = new("generate_image");

    /// <summary>The tool that shows the model a picture it drew. Its result replays verbatim with the call that drew it.</summary>
    public static readonly Tool ViewImageTool = new("view_image");

    /// <summary>The bridge a call the model made through it replays as (<see cref="Agent.ToolBridge"/>).</summary>
    private static readonly Tool BridgeTool = new(Agent.ToolBridge.Name);

    /// <summary>Whether a call of <paramref name="tool"/> holds what is not a reading, and is never cleared as one.</summary>
    public static bool ReplaysResult(Tool tool) =>
        tool == SkillTool || tool == QuestionTool || tool == GenerateImageTool || tool == ViewImageTool;

    /// <summary>A person's message as the model is sent it: the prompt, then the turn's reminder after a blank line.</summary>
    public static string WithReminder(string prompt, string? reminder) =>
        string.IsNullOrEmpty(reminder) ? prompt : $"{prompt}\n\n{reminder}";

    private static bool ReplaysResult(RecordedToolCall call) => ReplaysResult(call.Name) || call.Question is { Asks: true };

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

        for (var i = 0; i < replay.Turns.Count; i++)
        {
            // A question put for a tool is unanswered when the turn after it did not deliver the answers.
            var unanswered = i + 1 < replay.Turns.Count && !replay.Turns[i + 1].Turn!.Tools.Any(t => t.Question is { Answers: true });
            AppendTurn(messages, replay.Turns[i].Turn!, attributeSpeakers, attachment, unanswered);
        }

        Clear(messages, replay.Cleared);
        return messages;
    }

    // How much of a message the window had no room for is replayed.
    private const int UnreadHead = 600;

    /// <summary>
    /// Whether the turn failed because its request did not fit the window: its message, replayed whole, would keep every later
    /// request from fitting.
    /// </summary>
    private static bool Unread(ConversationTurnRecord turn) =>
        turn is { Outcome: TurnOutcome.Error, Error: ContextExceededException.UserMessage or ContextExceededException.MessageTooLong } && turn.UserPrompt.Length > 2 * UnreadHead;

    private static string Head(string prompt) =>
        prompt[..(char.IsHighSurrogate(prompt[UnreadHead - 1]) ? UnreadHead - 1 : UnreadHead)]
        + $"\n[This message was too long to be read: these are its first {UnreadHead} of {prompt.Length.ToString("N0", CultureInfo.InvariantCulture)} characters.]";

    /// <summary>
    /// Takes out of <paramref name="messages"/> what the context fitter took out of the requests before
    /// (<see cref="Interfaces.IConversationStore.AppendClearedAsync"/>), so the model reads the same text it read then.
    /// </summary>
    public static void Clear(List<LlmMessage> messages, ClearedContext cleared)
    {
        if (cleared.IsEmpty)
            return;

        var stands = new Dictionary<(string, int), string>();
        foreach (var result in cleared.Results)
            stands[(result.CallId, result.Characters)] = result.Stands;
        var pictures = cleared.Pictures.ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message is { Role: LlmRole.Tool, ToolCallId: { } id } && stands.TryGetValue((id, message.Content.Length), out var line))
                messages[i] = message.Shortened(line);
            else if (message.Images?.Any(p => p.Attachment is { } shown && pictures.Contains(shown)) == true)
                messages[i] = AttachmentMessage.WithoutPictures(message);
        }
    }

    /// <summary>
    /// Appends <paramref name="turn"/>'s messages to <paramref name="messages"/>: the user prompt with
    /// its attachments, each of this turn's responses with its calls and their results as the model read them, then the
    /// final reply.
    /// <paramref name="attributeSpeakers"/> labels the prompt with the display name recorded on the
    /// turn, for a conversation several people share. <paramref name="attachment"/> reads an attachment's
    /// bytes; one it cannot read, or every one when it is null, stands as a line naming the file.
    /// <paramref name="unanswered"/> marks a turn followed by one that did not answer the question the turn
    /// put for a tool.
    /// </summary>
    public static void AppendTurn(
        List<LlmMessage> messages, ConversationTurnRecord turn, bool attributeSpeakers,
        Func<string, StoredAttachment?>? attachment = null, bool unanswered = false)
    {
        var said = Unread(turn) ? Head(turn.UserPrompt) : turn.UserPrompt;
        var prompt = attributeSpeakers ? SpeakerAttribution.Compose(turn.UserDisplay, said) : said;
        // The prompt replays with the reminder it was sent with, as the model read it. A continuation has no prompt of its
        // own (it picks up after the turn before it): its reminder, when it was sent one, was a message of its own.
        if (turn.Attachments is not { Count: > 0 } attached)
        {
            if (turn.UserPrompt.Length > 0)
                messages.Add(LlmMessage.User(WithReminder(prompt, turn.Reminder)));
            else if (!string.IsNullOrEmpty(turn.Reminder))
                messages.Add(LlmMessage.User(turn.Reminder));
        }
        else
        {
            var loaded = new List<StoredAttachment>(attached.Count);
            var unread = new List<string>();
            foreach (var reference in attached)
            {
                if (attachment?.Invoke(reference.Id) is { } stored)
                    loaded.Add(stored.AsRecorded(reference));
                else
                    unread.Add(AttachmentMessage.Named(reference));
            }

            messages.Add(AttachmentMessage.User(
                WithReminder(unread.Count == 0 ? prompt : string.Join("\n\n", unread.Append(prompt)), turn.Reminder), loaded));
        }

        // Each response replays with its own calls, then one result per call: the pairing the live loop fed back, which
        // makes a replayed turn read as one that used tools rather than one that guessed, and keeps a call after the
        // results it was made from. What the person steered into the turn stands after the round it was delivered after.
        var steers = turn.Steers ?? [];
        var next = 0;
        var answered = 0;
        for (var start = 0; start < turn.Tools.Count;)
        {
            for (; next < steers.Count && steers[next].ReplyAt is null && steers[next].After <= answered; next++)
                messages.Add(LlmMessage.User(Agent.SteerMarker.Wrap(steers[next].Text)));

            var end = start + 1;
            if (turn.Tools[start].Round is { } round)
                while (end < turn.Tools.Count && turn.Tools[end].Round == round)
                    end++;

            var made = turn.Tools.Skip(start).Take(end - start).ToList();
            // A call made through the bridge replays as the bridge call the model wrote.
            messages.Add(LlmMessage.AssistantToolCalls([.. made.Select(t => t.Bridge is { } bridged
                ? new LlmToolCall(BridgeTool, bridged, t.CallId)
                : new LlmToolCall(t.Name, t.Arguments, t.CallId))]));
            foreach (var call in made)
            {
                var read = call.CallId is not null ? call.Read ?? call.Summary
                    : ReplaysResult(call) ? call.Summary
                    : ReplayedToolResult;
                if (call.Question is { Asks: true } && unanswered)
                    read += ToolQuestion.Unanswered;
                messages.Add(LlmMessage.Tool(call.Bridge is null ? call.Name : BridgeTool, read, call.CallId).EndingWith(call.Skill, call.IsError));
            }

            answered = end;
            start = end;
        }

        // A steer taken while the reply was written stands after the part of the reply written before it.
        var final = turn.Final ?? "";
        var replied = 0;
        foreach (var steer in steers.Skip(next))
        {
            if (steer.ReplyAt is { } at && at > replied && at <= final.Length)
            {
                messages.Add(LlmMessage.Assistant(final[replied..at].Trim()));
                replied = at;
            }
            messages.Add(LlmMessage.User(Agent.SteerMarker.Wrap(steer.Text)));
        }

        if (!string.IsNullOrWhiteSpace(final[replied..]))
            messages.Add(LlmMessage.Assistant(final[replied..].Trim()));
    }
}
