namespace TheKrystalShip.Harness.Holdings;

/// <summary>What becomes of one table when a conversation, or everything of a person's under an agent, is erased.</summary>
/// <param name="Table">The table, or a prefix ending in <c>*</c> for the tables another library keeps.</param>
/// <param name="Conversation">The rows that go with one conversation, over <c>$plugin</c>, <c>$subject</c>, <c>$key</c> and <c>$id</c>; null when none do.</param>
/// <param name="Person">The rows that go with everything of a person's, over <c>$plugin</c>, <c>$subject</c>, <c>$scope</c> and <c>$prefix</c>; null when none do.</param>
/// <param name="Why">Why nothing goes, or what else takes it away.</param>
internal sealed record Holding(string Table, string? Conversation, string? Person, string? Why = null);

/// <summary>
/// Every table of the harness's database, once, with what becomes of it. A table that is not here fails a test, so nothing new is
/// kept of a person without a decision on how it goes. <c>$scope</c> is the person as a conversation's key names them
/// (<see cref="Conversations.ConversationKeys"/>), and <c>$prefix</c> what every key of theirs begins with.
/// </summary>
internal static class HoldingsList
{
    private const string NoTurn =
        "NOT EXISTS (SELECT 1 FROM conversation_entries e WHERE e.plugin = past_out.plugin AND e.id = past_out.record_id)";

    /// <summary>A sub-agent's and a fork's own rows go by the same rules, one conversation at a time (<see cref="HoldingsStore"/>).</summary>
    public static IReadOnlyList<Holding> All { get; } =
    [
        new("conversation_entries", "plugin = $plugin AND conversation_id = $key", "plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix"),
        new("attachments", "plugin = $plugin AND conversation_id = $key", "plugin = $plugin AND owner = $scope"),
        new("images", "plugin = $plugin AND conversation_id = $key", "plugin = $plugin AND owner = $scope"),
        new("inbox_entries", "plugin = $plugin AND conversation_key = $key", "plugin = $plugin AND subject = $subject"),
        new("notices", "plugin = $plugin AND subject = $subject AND conversation_id = $id", "plugin = $plugin AND subject = $subject"),
        new("monitors", "plugin = $plugin AND subject = $subject AND json_extract(payload, '$.conversationId') = $id", "plugin = $plugin AND subject = $subject"),
        new("approval_entries", null, "plugin = $plugin AND person = $subject", "An answer given for good holds in every conversation"),
        new("memory_files", null, "plugin = $plugin AND person = $subject", "What was remembered from a conversation stays"),
        new("memory_entries", null, "plugin = $plugin AND person = $subject", "What was remembered from a conversation stays"),
        new("memory_changes", null, "plugin = $plugin AND person = $subject", "What was remembered from a conversation stays, and its question with it"),
        // After the turns: what is not to be found is remembered as long as its turn is kept, for a fork of the conversation.
        new("past_out", $"plugin = $plugin AND conversation_id = $key AND {NoTurn}", "plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix"),
        new("past_read", "plugin = $plugin AND conversation_id = $key", "plugin = $plugin AND (conversation_id = $scope OR substr(conversation_id, 1, length($prefix)) = $prefix)"),
        new("outside_sessions", "plugin = $plugin AND conversation_id = $key", "plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix",
            "The session itself is the vendor's program's, which is told to delete it (ITurnRunner.ForgetAsync)"),
        new("past_owed", null, null, "The numbers of turns whose words are still to leave the index; each goes once they have"),
        new("past_off", null, null, "A person who wants their conversations not searched wants that still"),

        new("emb_*", null, null, "A person's entries and turns leave the index with the memory and the conversations, the words of many turns in pieces right after (past_owed); the rest is the agents' knowledge"),
        new("person_entries", null, null, "What a person set about themselves is read by every agent, and is theirs to clear"),
        new("harness_knowledge_marks", null, null, "The agents' knowledge, which operators keep"),
        new("harness_memory_index", null, null, "Whether the index was made"),
        new("token_calibration", null, null, "How long the model's tokens are"),
        new("tool_switches", null, null, "The operators' switches"),
        new("hook_switches", null, null, "The operators' switches"),
        new("written_hooks", null, null, "The operators' hooks"),
        new("sqlite_*", null, null, "The database's own"),
    ];
}
