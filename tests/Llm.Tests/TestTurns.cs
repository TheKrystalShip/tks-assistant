using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>Builds the stored turns and messages the budget tests start from.</summary>
internal static class TestTurns
{
    public const string Plugin = "tests";

    public static ConversationTurnRecord Turn(
        string conversation, string prompt, string? final, params RecordedToolCall[] tools) => new()
    {
        ConversationId = conversation,
        StartedAt = DateTimeOffset.UtcNow,
        CompletedAt = DateTimeOffset.UtcNow,
        UserPrompt = prompt,
        SystemPromptHash = "h",
        Tools = tools,
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = final,
    };

    public static RecordedToolCall Call(string name, string result = "ok") =>
        new(new Tool(name), ToolArguments.Of(("instance_name", "terraria-1")), result, 5);

    public static Task<long> AppendAsync(
        IConversationStore store, string conversation, string prompt, string? final, params RecordedToolCall[] tools) =>
        store.AppendTurnAsync(Plugin, Turn(conversation, prompt, final, tools));

    /// <summary>A tool round as the loop builds it: the assistant's call, then its result.</summary>
    public static IEnumerable<LlmMessage> Round(string tool, string output, string id)
    {
        yield return LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool(tool), ToolArguments.Of(("instance_name", "x")), id)]);
        yield return LlmMessage.Tool(new Tool(tool), output, id);
    }

    /// <summary>True when every tool result follows the assistant message that called it.</summary>
    public static bool CallsAreNeverSeparatedFromResults(IReadOnlyList<LlmMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role != LlmRole.Tool)
                continue;

            var j = i - 1;
            while (j >= 0 && messages[j].Role == LlmRole.Tool)
                j--;
            if (j < 0 || messages[j].ToolCalls is not { Count: > 0 })
                return false;
        }

        return true;
    }
}
