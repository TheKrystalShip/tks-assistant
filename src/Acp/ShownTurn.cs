using System.Text;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Acp;

/// <summary>
/// One turn as the client is shown it: live, a frame at a time, or whole from the history. Its messages and tool calls are
/// named after the message the turn answers, so no two turns of a session share a name.
/// </summary>
internal sealed class ShownTurn(Connection client, string sessionId, string messageId)
{
    private readonly List<string> _said = [];
    private readonly HashSet<string> _working = [];
    private string? _message;
    private string? _thought;
    private int _named;

    /// <summary>The question the turn ended on, when it asked one alone.</summary>
    public AskedQuestion? Asked { get; private set; }

    public void User(string text, string? id = null)
    {
        _message = _thought = null;
        Tell(new UserMessage(id ?? messageId, Text(text)));
    }

    /// <summary>Shows a frame of the turn. Those that say how the turn stands are the session's.</summary>
    public void Show(HarnessFrame frame)
    {
        switch (frame)
        {
            case TextDeltaFrame { Text.Length: > 0 } text:
                _thought = null;
                if (_message is null)
                    _said.Add(_message = NewId());
                Tell(new AgentMessageChunk(_message, new TextBlock(text.Text)));
                break;

            case TextResetFrame:
                foreach (var id in _said)
                    Tell(new AgentMessage(id, []));
                _said.Clear();
                _message = null;
                break;

            case ThinkingDeltaFrame { Text.Length: > 0 } thinking:
                _message = null;
                Tell(new AgentThoughtChunk(_thought ??= NewId(), new TextBlock(thinking.Text)));
                break;

            case InputDeliveredFrame { MessageId: { } id } delivered:
                User(delivered.Text, id);
                break;

            case ToolStartedFrame started:
                _message = _thought = null;
                _working.Add(started.CallId);
                Tell(new ToolCallUpdate(
                    CallId(started.CallId), started.Tool, started.Title ?? started.Tool, KindOf(started.Class), ToolStatus.InProgress));
                break;

            case ToolProgressFrame progress:
                Tell(new ToolCallUpdate(CallId(progress.CallId), Content: Content(progress.Text)));
                break;

            case ToolSuccessFrame done:
                _working.Remove(done.CallId);
                Tell(new ToolCallUpdate(CallId(done.CallId), Status: ToolStatus.Completed, Content: Content(done.Text)));
                break;

            case ToolFailedFrame failed:
                _working.Remove(failed.CallId);
                Tell(new ToolCallUpdate(CallId(failed.CallId), Status: ToolStatus.Failed, Content: Content(failed.Text)));
                break;

            case QuestionFrame asked:
                Questions(asked.Questions);
                break;

            case StepEndedFrame { Usage.ContextWindow: > 0 } step:
                Tell(new UsageUpdate(step.Usage.UsedTokens, step.Usage.ContextWindow));
                break;
        }
    }

    /// <summary>Gives the calls that did not come to an end their last status.</summary>
    public void EndCalls(string status)
    {
        foreach (var id in _working)
            Tell(new ToolCallUpdate(CallId(id), Status: status));
        _working.Clear();
    }

    /// <summary>Shows a reply that was not sent as it was written.</summary>
    public void Final(string? text)
    {
        // An unattended turn whose whole reply is this mark has nothing to tell the person.
        if (_said.Count == 0 && !string.IsNullOrWhiteSpace(text) && text.Trim() != "[SILENT]")
            Tell(new AgentMessage(NewId(), Text(text)));
    }

    /// <summary>Shows a turn of the history whole.</summary>
    public void Replay(HistoryTurn turn)
    {
        if (turn.Source is null)
            User(turn.Prompt);
        if (!string.IsNullOrWhiteSpace(turn.Thinking))
            Tell(new AgentThought(NewId(), Text(turn.Thinking)));

        for (var i = 0; i <= turn.Tools.Count; i++)
        {
            foreach (var steer in turn.Steers.Where(s => i == turn.Tools.Count ? s.After >= i : s.After == i))
                User(steer.Text, steer.MessageId ?? NewId());
            if (i == turn.Tools.Count)
                break;

            var tool = turn.Tools[i];
            Tell(new ToolCallUpdate(
                NewId(), tool.Tool, tool.Title ?? tool.Tool, KindOf(tool.Class), tool.IsError ? ToolStatus.Failed : ToolStatus.Completed,
                Content(tool.Summary)));
            if (tool.Questions is { Count: > 0 } questions)
                Questions(questions);
        }

        Final(turn.Final);
    }

    /// <summary>What an ask is about, with the lines each edit takes out and puts in.</summary>
    public static string? Describe(PermissionRequest request)
    {
        var text = new StringBuilder(request.Summary);
        foreach (var edit in request.Edits ?? [])
        {
            var (before, after) = (edit.Before.Split('\n'), edit.After.Split('\n'));
            var shorter = Math.Min(before.Length, after.Length);
            var start = 0;
            while (start < shorter && before[start] == after[start])
                start++;
            var end = 0;
            while (end < shorter - start && before[^(end + 1)] == after[^(end + 1)])
                end++;

            text.Append("\n\n").Append(edit.Path).Append(", line ").Append((edit.StartLine ?? 1) + start).Append("\n\n````diff\n");
            foreach (var line in before[start..^end])
                text.Append("- ").Append(line).Append('\n');
            foreach (var line in after[start..^end])
                text.Append("+ ").Append(line).Append('\n');
            text.Append("````");
        }

        return text.Length == 0 ? null : text.ToString().Trim();
    }

    public string CallId(string callId) => $"{messageId}/{callId}";

    private void Questions(IReadOnlyList<AskedQuestion> questions)
    {
        Asked = questions.Count == 1 ? questions[0] : null;
        var text = new StringBuilder();
        foreach (var question in questions)
        {
            text.Append(question.Question).Append("\n\n");
            foreach (var option in question.Options)
                text.Append("- ").Append(option.Label).Append(option.Description is { Length: > 0 } more ? $": {more}" : "").Append('\n');
            text.Append('\n');
        }

        _message = null;
        Tell(new AgentMessage(NewId(), Text(text.ToString().Trim())));
    }

    private void Tell(SessionUpdate update) => client.Tell(sessionId, update);

    private string NewId() => $"{messageId}/{++_named}";

    private static IReadOnlyList<ContentBlock> Text(string text) => [new TextBlock(text)];

    private static IReadOnlyList<ToolContent>? Content(string text) => text.Length == 0 ? null : [new ToolContent(new TextBlock(text))];

    private static string KindOf(string? toolClass) => toolClass is "read" or "search" or "fetch" ? toolClass : "other";
}
