using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness;

/// <summary>
/// Where the harness keeps its state on disk, resolved once from the conversation database's path: the directory
/// holds the database, the web-search counts, the grants and every agent's knowledge folder.
/// </summary>
public sealed class HarnessState(IOptions<ConversationOptions> conversation)
{
    /// <summary>The conversation database's file.</summary>
    public string DatabasePath { get; } = Path.GetFullPath(ConversationDatabase.PathOf(conversation.Value));

    /// <summary>The state directory: the database file's.</summary>
    public string Directory { get; } = ConversationDatabase.StateDirectoryOf(conversation.Value);
}
