namespace TheKrystalShip.Llm.Conversation;

/// <summary>The database file the conversation and memory stores share, and whatever keeps its state beside them.</summary>
public static class ConversationDatabase
{
    /// <summary>
    /// The file <paramref name="options"/> names: a configured path, otherwise <c>conversations.db</c> beside the host's
    /// binary, so the stores always have a home.
    /// </summary>
    public static string PathOf(ConversationOptions options) =>
        string.IsNullOrWhiteSpace(options.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : options.DatabasePath;

    /// <summary>The directory the database file is in: the host's state directory, where everything the harness keeps on disk lives.</summary>
    public static string StateDirectoryOf(ConversationOptions options) =>
        Path.GetDirectoryName(Path.GetFullPath(PathOf(options)))!;
}
