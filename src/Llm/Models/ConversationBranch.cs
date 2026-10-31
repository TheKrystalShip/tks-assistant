namespace TheKrystalShip.Llm.Models;

/// <summary>
/// Where a branch came from: the conversation it was made from and the last turn it keeps. A branch is an
/// ordinary conversation with this one more fact; reading its history follows the cut into the parent.
/// </summary>
/// <param name="ParentConversationId">The stored key of the conversation the branch was made from.</param>
/// <param name="ThroughRecordId">
/// The last turn the branch keeps, by its entry id; <c>null</c> when it keeps nothing (a branch from a
/// conversation's first message).
/// </param>
/// <param name="ParentTitle">What the parent is called, by its own first prompt.</param>
/// <param name="ParentDeleted">Whether the parent is soft-deleted, or gone.</param>
public sealed record BranchSource(
    string ParentConversationId, long? ThroughRecordId, string ParentTitle, bool ParentDeleted);

/// <summary>One branch of a conversation, as the conversation lists its own.</summary>
/// <param name="ConversationId">The stored key of the branch.</param>
/// <param name="Title">The branch's own title: its first prompt.</param>
/// <param name="ThroughRecordId">The last turn of the parent the branch keeps; <c>null</c> when it keeps none.</param>
public sealed record BranchListing(string ConversationId, string Title, long? ThroughRecordId);

/// <summary>How an attempt to branch a conversation ended.</summary>
public enum BranchOutcome
{
    /// <summary>The branch was written.</summary>
    Created,

    /// <summary>The id already is this branch of this conversation, cut at the same turn.</summary>
    Exists,

    /// <summary>The conversation to branch does not exist.</summary>
    UnknownConversation,

    /// <summary>The cut names a turn the conversation does not hold, its own or inherited.</summary>
    NotATurn,

    /// <summary>The branch's id already names a conversation that is not this branch.</summary>
    Conflict,
}
