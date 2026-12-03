using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>How a request's messages become the engine's: the one place the client that sends them and the counter that renders them agree.</summary>
internal static class LiteRtLmWire
{
    // The leading system messages are the instruction; the rest is the history, its empty model messages passed over.
    internal static (string System, List<LlmMessage> History) Split(IReadOnlyList<LlmMessage> messages)
    {
        var lead = messages.TakeWhile(m => m.Role == LlmRole.System).ToList();
        return (string.Join("\n\n", lead.Select(m => m.Content)), [.. messages.Skip(lead.Count).Where(Meaningful)]);
    }

    internal static bool Meaningful(LlmMessage message) =>
        message.Role != LlmRole.Assistant || !string.IsNullOrWhiteSpace(message.Content) || message.ToolCalls is { Count: > 0 };

    // How many messages from index make one engine message.
    internal static int Run(List<LlmMessage> messages, int index)
    {
        if (messages[index].Role != LlmRole.Tool)
            return 1;
        var end = index;
        while (end < messages.Count && messages[end].Role == LlmRole.Tool)
            end++;
        return end - index;
    }

    internal static LiteRtLmMessage Group(List<LlmMessage> group)
    {
        var first = group[0];
        return first.Role switch
        {
            LlmRole.Tool => new LiteRtLmMessage(
                LiteRtLmMessage.ToolRole,
                ToolResponses: [.. group.Select(m => new LiteRtLmToolResponse(m.ToolName?.Name ?? "", m.Content))]),
            LlmRole.Assistant => new LiteRtLmMessage(
                LiteRtLmMessage.Model,
                first.Content,
                ToolCalls: first.ToolCalls is { Count: > 0 } calls
                    ? [.. calls.Select(c => new LiteRtLmToolCall(c.Name.Name, c.Arguments.GetRawText()))]
                    : null),
            LlmRole.System => new LiteRtLmMessage(LiteRtLmMessage.System, first.Content),
            _ => new LiteRtLmMessage(
                LiteRtLmMessage.User,
                first.Content,
                first.Images is { Count: > 0 } images ? [.. images.Select(i => new LiteRtLmImage(i.MimeType, i.Bytes))] : null),
        };
    }

    internal static LiteRtLmTool Declaration(LlmToolDefinition tool) =>
        new(tool.Name, tool.Description, tool.ParametersSchema.GetRawText());

    // Whether the message the engine holds is the one the history replays: the same, or the person's message as it
    // was sent with what followed it then (the loop's reminder, after a blank line), which the history replays
    // without, since a reminder is never recorded. The engine holds what the model read, so the conversation goes on.
    internal static bool Holds(LlmMessage held, LlmMessage replayed)
    {
        if (Same(held, replayed))
            return true;
        if (held.Role != LlmRole.User || replayed.Role != LlmRole.User || (held.Images?.Count ?? 0) != (replayed.Images?.Count ?? 0))
            return false;
        var sent = held.Content.Trim();
        var kept = replayed.Content.Trim();
        return kept.Length > 0 && sent.Length > kept.Length && sent.StartsWith(kept, StringComparison.Ordinal)
            && sent.AsSpan(kept.Length).StartsWith("\n\n", StringComparison.Ordinal);
    }

    // Two messages the model reads alike: their call ids are the provider's own and are left out.
    internal static bool Same(LlmMessage a, LlmMessage b) =>
        a.Role == b.Role
        && a.Content.Trim() == b.Content.Trim()
        && a.ToolName == b.ToolName
        && (a.Images?.Count ?? 0) == (b.Images?.Count ?? 0)
        && (a.ToolCalls?.Count ?? 0) == (b.ToolCalls?.Count ?? 0)
        && (a.ToolCalls ?? []).Zip(b.ToolCalls ?? []).All(p => p.First.Name == p.Second.Name && JsonElement.DeepEquals(p.First.Arguments, p.Second.Arguments));
}
