using System.Globalization;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Acp;

/// <summary>
/// One turn as the client is shown it: live, a frame at a time, or whole from the history. Its messages and tool calls are
/// named after the message the turn answers, so no two turns of a session share a name.
/// </summary>
internal sealed class ShownTurn(Connection client, string sessionId, string messageId)
{
    /// <summary>The turn at the harness and the session's other work, on a turn that is shown live.</summary>
    public (string TurnId, Work Work)? Live { get; init; }

    /// <summary>Told of a sub-agent a call gave work to, before the call names its session.</summary>
    public Action<SubagentInfo>? Started { get; init; }

    /// <summary>Whether the last questions are the session's to ask, by a form.</summary>
    public bool Forms { get; init; }

    private readonly List<string> _said = [];
    private readonly HashSet<string> _working = [];
    private readonly Dictionary<string, TodoList> _lists = [];
    private (string CallId, string Text)? _done;
    private string? _compaction;
    private string? _message;
    private string? _thought;
    private int _named;

    /// <summary>The questions the turn ended on, and the call that asked them.</summary>
    public (string? CallId, IReadOnlyList<AskedQuestion> Questions)? Asked { get; private set; }

    public void User(string text, string? id = null, IReadOnlyList<ContentBlock>? files = null)
    {
        _message = _thought = null;
        Tell(new UserMessage(
            id ?? messageId, files is null ? Text(text) : [.. text.Length == 0 ? [] : Text(text), .. files],
            id is not null ? new Meta { Steers = messageId } : Live is { } live ? new Meta { TurnId = live.TurnId } : null));
    }

    /// <summary>Shows a frame of the turn. Those that say how the turn stands are the session's.</summary>
    public void Show(HarnessFrame frame)
    {
        if (frame is CompactingFrame)
        {
            if (_compaction is null)
                Tell(new CompactionUpdate(_compaction = NewId(), CompactionStatus.InProgress));
            return;
        }

        EndCompaction(CompactionStatus.Completed);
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
                TellCall(started.CallId, terminal => new ToolCallUpdate(
                    CallId(started.CallId), started.Tool, started.Title ?? started.Tool, KindOf(started.Class), ToolStatus.InProgress,
                    terminal is null ? null : [terminal], Input(started.Arguments), Locations: FileOf(started.Tool, started.Arguments)));
                if (ListOf(started.Tool, started.Arguments) is { } list)
                    _lists[started.CallId] = list;
                break;

            case ToolProgressFrame progress:
                Tell(new ToolCallUpdate(CallId(progress.CallId), Content: Content(progress.Text)));
                break;

            case ToolSuccessFrame done:
                _working.Remove(done.CallId);
                var child = ChildOf(done.Tool, done.Card);
                if (child is not null)
                    Started?.Invoke(child);
                // A command's terminal shows what it printed, and the result repeats it.
                TellCall(done.CallId, terminal => terminal is null
                    ? new ToolCallUpdate(CallId(done.CallId), Status: ToolStatus.Completed,
                        Content: child is null ? Content(done.Text) : [.. Content(done.Text) ?? [], new ToolSession(child.Id)])
                    : new ToolCallUpdate(CallId(done.CallId), Status: ToolStatus.Completed, Content: [terminal], RawOutput: done.Text));
                _done = (done.CallId, done.Text);
                if (_lists.Remove(done.CallId, out var written))
                    Plan(written);
                break;

            case ToolFailedFrame failed:
                _working.Remove(failed.CallId);
                TellCall(failed.CallId, terminal => new ToolCallUpdate(
                    CallId(failed.CallId), Status: ToolStatus.Failed, Content: [.. terminal is null ? [] : (ToolContent[])[terminal], .. Content(failed.Text) ?? []]));
                break;

            case ToolConfirmationFrame { Confirmation.Edits: { Count: > 0 } edits } changed:
                Tell(new ToolCallUpdate(CallId(changed.CallId), Content:
                    [.. (_done is { } done1 && done1.CallId == changed.CallId ? Content(done1.Text) : null) ?? [], .. Diff(edits)!]));
                break;

            case QuestionFrame asked:
                Questions(asked.Questions, CallId(asked.CallId));
                break;

            case StepEndedFrame { Usage.ContextWindow: > 0 } step:
                Tell(new UsageUpdate(step.Usage.UsedTokens, step.Usage.ContextWindow));
                break;
        }
    }

    /// <summary>Gives the calls that did not come to an end their last status.</summary>
    public void EndCalls(string status)
    {
        EndCompaction(CompactionStatus.Failed);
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
    /// <param name="turn">The turn.</param>
    /// <param name="files">What the person attached to it.</param>
    /// <param name="last">Whether nothing came after it.</param>
    public void Replay(HistoryTurn turn, IReadOnlyList<ContentBlock> files, bool last)
    {
        if (turn.Source is null)
            User(turn.Prompt, files: files);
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
                [.. Content(tool.Summary) ?? [], .. Diff(tool.Confirmation?.Edits) ?? []], Input(tool.Arguments), Locations: FileOf(tool.Tool, tool.Arguments)));
            if (!tool.IsError && ListOf(tool.Tool, tool.Arguments) is { } list)
                Plan(list);
            if (tool.Questions is { Count: > 0 } questions)
                Questions(questions, null, last && i == turn.Tools.Count - 1);
        }

        Final(turn.Final);
    }

    /// <summary>Edits as a patch, each with up to three lines around what changes; null when there are none.</summary>
    public static IReadOnlyList<ToolContent>? Diff(IReadOnlyList<ChangeEdit>? edits)
    {
        if (edits is not { Count: > 0 })
            return null;

        var patch = new StringBuilder();
        foreach (var edit in edits)
        {
            var (before, after) = (Lines(edit.Before), Lines(edit.After));
            var shorter = Math.Min(before.Length, after.Length);
            var start = 0;
            while (start < shorter && before[start] == after[start])
                start++;
            var end = 0;
            while (end < shorter - start && before[^(end + 1)] == after[^(end + 1)])
                end++;

            var lead = Math.Min(start, 3);
            var tail = Math.Min(end, 3);
            var (gone, put) = (before[start..^end], after[start..^end]);
            var line = (edit.StartLine ?? 1) + start - lead;
            patch.Append(CultureInfo.InvariantCulture, $"diff --git a/{edit.Path} b/{edit.Path}\n--- {(before.Length == 0 ? "/dev/null" : $"a/{edit.Path}")}\n+++ b/{edit.Path}\n")
                .Append(CultureInfo.InvariantCulture, $"@@ -{(before.Length == 0 ? 0 : line)},{lead + gone.Length + tail} +{line},{lead + put.Length + tail} @@\n");
            Append(' ', before[(start - lead)..start]);
            Append('-', gone);
            Append('+', put);
            Append(' ', before[(before.Length - end)..(before.Length - end + tail)]);
        }

        return [new ToolDiff([.. edits.Select(e => new DiffChange(e.Before.Length == 0 ? "add" : "modify", e.Path))], new DiffPatch(patch.ToString()))];

        void Append(char mark, string[] lines)
        {
            foreach (var text in lines)
                patch.Append(mark).Append(text).Append('\n');
        }
    }

    // A text's lines: what ends one begins no other.
    private static string[] Lines(string text) => text.Length == 0 ? [] : (text.EndsWith('\n') ? text[..^1] : text).Split('\n');

    public string CallId(string callId) => $"{messageId}/{callId}";

    private void Questions(IReadOnlyList<AskedQuestion> questions, string? callId, bool open = true)
    {
        Asked = (callId, questions);
        if (Forms && open)
            return;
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

    // The conversation has one list, which each call of the tool writes whole.
    private void Plan(TodoList list) => Tell(new PlanUpdate(new Plan("todo",
        [.. list.Todos!.Where(t => t is { Content: not null, Status: not null }).Select(t => new PlanEntry(t.Content!, t.Status!))])));

    private static TodoList? ListOf(string tool, JsonElement arguments)
    {
        if (tool != "todowrite" || arguments.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return arguments.Deserialize(AcpJsonContext.Default.TodoList) is { Todos: not null } list ? list : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The file a file tool was given, when the call names it whole: only the harness knows where a relative path starts.
    private static IReadOnlyList<ToolLocation>? FileOf(string tool, JsonElement arguments)
    {
        if (tool is not ("read" or "write" or "edit" or "grep" or "glob") || arguments.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return arguments.Deserialize(AcpJsonContext.Default.FileArguments)?.Path is { } path && Path.IsPathFullyQualified(path) ? [new ToolLocation(path)] : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void EndCompaction(string status)
    {
        if (_compaction is { } id)
            Tell(new CompactionUpdate(id, status));
        _compaction = null;
    }

    // The sub-agent on the card of the call that started it or gave it more to do.
    private static SubagentInfo? ChildOf(string tool, JsonElement? card)
    {
        if (tool != "subagent" || card is not { ValueKind: JsonValueKind.Object } drawn)
            return null;
        try
        {
            return drawn.Deserialize(AgentContractsJsonContext.Default.SubagentInfo) is { Id.Length: > 0 } child ? child : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void TellCall(string callId, Func<ToolTerminal?, ToolCallUpdate> shown)
    {
        if (Live is { } live)
            live.Work.Call(live.TurnId, callId, shown);
        else
            Tell(shown(null));
    }

    // A call's arguments go to the client as the model wrote them.
    private static JsonElement? Input(JsonElement arguments) => arguments.ValueKind == JsonValueKind.Object ? arguments : null;

    private void Tell(SessionUpdate update) => client.Tell(sessionId, update);

    private string NewId() => $"{messageId}/{++_named}";

    private static IReadOnlyList<ContentBlock> Text(string text) => [new TextBlock(text)];

    private static IReadOnlyList<ToolContent>? Content(string text) => text.Length == 0 ? null : [new ToolText(new TextBlock(text))];

    private static string KindOf(string? toolClass) => toolClass is "read" or "search" or "fetch" ? toolClass : "other";
}
