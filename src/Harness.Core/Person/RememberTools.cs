using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>remember</c> and <c>forget</c>: the model's memory of a person, lines of free text it saves and removes. The
/// person's profile fields are theirs to set, through the plugin's own screens; the model reads them in the person
/// block and never writes one.
/// </summary>
internal sealed class RememberTools(string subject, MemoryTools memory, MemoryToolNames names, MemorySource? source = null)
{
    // The same on both tools, so the catalog is the same bytes whether a turn or a review of the conversation calls them.
    private static LlmToolParameter Quote { get; } = new(
        "quote",
        "Leave it out when you answer the person. When you are reviewing the conversation: a short exact quote, from a message "
        + "of the person or a tool result in it, that shows this.",
        Required: false);

    /// <summary>The definition of <c>remember</c>.</summary>
    public static LlmToolDefinition Remember(MemoryOptions limits) => new(
        new Tool(BaseTools.Remember),
        $"Fails, and says why, when the text is empty or past {limits.MaxSummaryLength} characters; a full memory drops its oldest line and says which.\n"
        + "Saves one thing the person told you about themselves or asked you to keep, so every later conversation knows it.\n"
        + "- Only what they said: never the time, the reminder, or what a tool returned.\n"
        + "- Not what the memory or the person block already holds.\n"
        + "- Write it as you would tell someone else: \"Their sister Ana's birthday is 2 May.\"",
        [
            new LlmToolParameter("text", $"The thing to keep, as one short sentence about the person; at most {limits.MaxSummaryLength} characters."),
            Quote,
        ])
    {
        Title = "Remember",
        Kind = ToolClasses.Write,
    };

    /// <summary>The definition of <c>forget</c>.</summary>
    public static LlmToolDefinition Forget { get; } = new(
        new Tool(BaseTools.Forget),
        "Fails and lists the saved lines when none, or several, hold the words.\n"
        + "Removes a saved line from the memory, when the person says it is wrong or no longer holds.",
        [new LlmToolParameter("text", "Words from the saved line to remove."), Quote])
    {
        Title = "Forget",
        Kind = ToolClasses.Write,
    };

    // The person is the turn's, set when the tools are built and never taken from the model's arguments.
    public async Task<ToolOutput> RememberAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        using (MemoryOwner.BeginTurn(subject))
            return await memory.RememberAsync(call, names, source, null, cancellationToken);
    }

    public async Task<ToolOutput> ForgetAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        using (MemoryOwner.BeginTurn(subject))
            return await memory.ForgetAsync(call, names, source, null, cancellationToken);
    }
}
