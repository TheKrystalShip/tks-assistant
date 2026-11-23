namespace TheKrystalShip.Agent.Commands;

/// <summary>
/// The commands every TheKrystalShip assistant offers: <c>help</c>, <c>tools</c>, <c>compact</c>,
/// <c>new</c>, <c>memory</c>, <c>profile</c> and <c>think</c>.
/// </summary>
/// <remarks>
/// The words are the library's and the action is the host's: whoever may talk to the assistant may run
/// them, and what that action is called is the host's authority to name. A host composes its catalog
/// from these and its own, and may leave any of these out.
/// </remarks>
public static class BaselineCommands
{
    public const string Help = "help";
    public const string Tools = "tools";
    public const string Compact = "compact";
    public const string New = "new";
    public const string Memory = "memory";
    public const string Profile = "profile";
    public const string Think = "think";

    /// <summary>
    /// The baseline commands, in the order a surface shows them, each needing
    /// <paramref name="chatAction"/> — the action that admits somebody to the conversation at all.
    /// </summary>
    public static IReadOnlyList<ChatCommand> All(string chatAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatAction);
        return
        [
            new(Help, "Show what you can type here", chatAction, Mutates: false, Options: []),
            new(Tools, "Show what the assistant can do for you", chatAction, Mutates: false, Options: []),
            new(Compact, "Summarize this conversation in place to free up context",
                chatAction, Mutates: true, Options: []),
            // In a conversation several people share, starting over clears it for all of them, which
            // needs the host's action for clearing a shared conversation as well — checked where the
            // command runs, since only there is it known which kind of conversation this is.
            new(New, "Start a fresh conversation", chatAction, Mutates: true, Options: []),
            // Listing only. Dropping ONE memory needs to name it, and nothing here takes free text — so
            // that is DELETE /memories/{key} and the surfaces that render this list.
            new(Memory, "Show what the assistant remembers about you",
                chatAction, Mutates: false, Options: []),
            // Listing only, as memory is: a field is set or cleared through the person routes and the surfaces
            // that render this.
            new(Profile, "Show what the assistant knows about you and what holds for you now",
                chatAction, Mutates: false, Options: []),
            new(Think, "Whether the assistant reasons step by step before answering",
                chatAction, Mutates: true, Options: [ChatCommandCatalog.StateOption("step-by-step reasoning")]),
        ];
    }
}
