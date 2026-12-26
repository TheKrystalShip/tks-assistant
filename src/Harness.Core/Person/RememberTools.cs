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
/// <param name="isNote">Whether a key names one of the agent's reference notes and nothing the person saved.</param>
/// <param name="saved">Told the key of each line once it is saved.</param>
internal sealed class RememberTools(
    string subject, MemoryTools memory, MemoryToolNames names, MemorySource? source = null,
    Func<string, CancellationToken, Task<bool>>? isNote = null, Action<string>? saved = null)
{
    // The same on both tools and in every request, so a turn and the memory review share one catalog and the review reuses
    // the turn's prefix; the review requires it (MemoryReview).
    private static LlmToolParameter Quote { get; } = new(
        "quote", "When saving from the conversation: the person's or a tool's exact words that show it.", Required: false);

    /// <summary>The definition of <c>remember</c>.</summary>
    public static LlmToolDefinition Remember(MemoryOptions limits) => new(
        new Tool(BaseTools.Remember),
        "Saves one thing the person told you about themselves or asked you to keep, so every later conversation knows it.\n"
        + "- Only what they said and what lasts: never the time, the reminder, or what a tool returned.\n"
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
        "Removes the saved line that holds the words, when the person says it is wrong or no longer holds.",
        [new LlmToolParameter("text", "Words from the saved line to remove, or its key."), Quote])
    {
        Title = "Forget",
        Kind = ToolClasses.Write,
    };

    // The person is the turn's, set when the tools are built and never taken from the model's arguments.
    public async Task<ToolOutput> RememberAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        using (MemoryOwner.BeginTurn(subject))
            return await memory.RememberAsync(call, names, source, change => saved?.Invoke(change.Key), cancellationToken);
    }

    /// <summary>What <c>forget</c> answers when it is given the key of one of the agent's reference notes.</summary>
    public const string NoteRefusal =
        "That is one of this assistant's reference notes, not something saved for this person; it can't be forgotten here.";

    public async Task<ToolOutput> ForgetAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        if (call.Arg("text")?.Trim() is { } named && MemoryOwners.IsKnowledgeKey(named) && isNote is not null
            && await isNote(named, cancellationToken))
            return ToolOutput.Failure(NoteRefusal);

        using (MemoryOwner.BeginTurn(subject))
            return await memory.ForgetAsync(call, names, source, null, cancellationToken);
    }
}
