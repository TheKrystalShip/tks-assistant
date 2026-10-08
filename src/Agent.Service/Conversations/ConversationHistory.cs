using System.Text.Json;

using TheKrystalShip.Agent.Service.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Conversations;

// A caller's own conversations, read back: the listing and one transcript, so history survives a new
// browser or device because it lives here rather than only in a client. Who the caller is stays the host's
// to resolve, so a caller can only ever list and read their own. The transcript reuses the turn stream's
// field names (tool, thinking, usage), so a client re-scaffolds an old conversation through the same render
// path it uses for a live turn.

/// <summary>
/// One row of <c>GET /conversations</c>. <see cref="Id"/> is the per-chat id the client sent as
/// <c>conversationId</c> (empty for the caller's bare conversation). <see cref="Title"/> is never null and
/// never something a client composes: two surfaces must show one conversation under one name.
/// <see cref="Think"/> and <see cref="Autorun"/> are the switches standing on it, effective — resolved
/// against the host's default — so one listing re-states what every conversation is set to.
/// </summary>
public sealed record ConversationSummaryDto(
    string Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt,
    int TurnCount,
    bool Think,
    bool Autorun);

/// <summary>
/// <c>GET /conversations/{id}</c>: one chat's whole transcript, oldest first — turns and compaction
/// checkpoints as they happened, since compaction changes only what the model replays.
/// </summary>
/// <param name="Id">The per-chat id, as the client addresses it.</param>
/// <param name="Entries">The transcript, oldest first.</param>
/// <param name="Think">Whether the next turn reasons first — the effective value.</param>
/// <param name="Autorun">Whether the next turn runs authorized actions without asking.</param>
/// <param name="Pending">
/// Proposals still waiting on this caller here, as the payload the live <c>command.proposed</c> frame
/// carries (<see cref="Turns.IAssistantPendingProposals"/>).
/// </param>
public sealed record ConversationHistoryDto(
    string Id,
    IReadOnlyList<ConversationHistoryEntryDto> Entries,
    bool Think,
    bool Autorun,
    IReadOnlyList<object>? Pending = null);

/// <summary>
/// One history entry: <c>turn</c> (then <see cref="Turn"/> is set) or <c>checkpoint</c> (then
/// <see cref="CheckpointSummary"/> is set — a compaction recap a client shows as a divider).
/// </summary>
public sealed record ConversationHistoryEntryDto(
    string Kind,
    DateTimeOffset CreatedAt,
    ConversationTurnDto? Turn = null,
    string? CheckpointSummary = null,
    DateTimeOffset? StartedAt = null,
    long TurnId = 0,
    TurnFeedbackDto? Feedback = null);

/// <summary>
/// The verdict its owner left on one turn: <c>"up"</c> or <c>"down"</c>, and what they wrote about a
/// thumbs-down. An unrated turn carries none rather than a neutral one — "not asked" and "answered
/// indifferently" are different facts.
/// </summary>
public sealed record TurnFeedbackDto(string Rating, string? Note, DateTimeOffset At);

/// <summary>
/// <c>POST /conversations/{id}/turns/{turnId}/feedback</c>: <see cref="Rating"/> is <c>"up"</c>,
/// <c>"down"</c>, or null to withdraw a verdict; <see cref="Note"/> is kept on a thumbs-down only.
/// </summary>
public sealed record TurnFeedbackRequest(string? Rating, string? Note);

/// <summary>
/// One completed turn: what was asked, the reply, whether it reasoned and what, the tools it called in
/// order, its token usage, and its outcome (<c>ok</c>, <c>error</c>, <c>capHit</c>, <c>cancelled</c>,
/// <c>empty</c>, lower-cased).
/// </summary>
public sealed record ConversationTurnDto(
    string Prompt,
    string? Final,
    bool Think,
    string? Thinking,
    IReadOnlyList<ConversationToolDto> Tools,
    UsageDto? Usage,
    string Outcome);

/// <summary>
/// One tool call within a turn, with the live <c>tool.result</c>'s field names, so a client re-scaffolds
/// the tool from history exactly as it does live.
/// </summary>
public sealed record ConversationToolDto(
    string Tool,
    JsonElement Arguments,
    string Summary,
    JsonElement? Result = null);

/// <summary>Projects the store's log into the read-back shapes. Pure mapping: no storage, no identity.</summary>
public static class ConversationHistory
{
    /// <summary>
    /// The client-facing chat id of a stored key under <paramref name="chats"/> — the caller's own prefix
    /// (<see cref="IAssistantCallers.ChatsOf"/>). Empty for the bare conversation keyed by the prefix alone.
    /// </summary>
    public static string ChatIdOf(string conversationId, string chats)
    {
        var prefix = chats + ":";
        return conversationId.StartsWith(prefix, StringComparison.Ordinal)
            ? conversationId[prefix.Length..]
            : string.Empty;
    }

    /// <param name="summary">The stored index entry.</param>
    /// <param name="chats">The caller's own prefix, stripped to give the client-facing id.</param>
    /// <param name="thinkDefault">
    /// What thinking falls back to when the conversation never set it — the host's configured value, so
    /// the listing states what the next turn would do. Auto-run's floor is false: nothing else is safe to
    /// assume of a conversation nobody has armed.
    /// </param>
    public static ConversationSummaryDto Summary(ConversationSummary summary, string chats, bool thinkDefault) =>
        new(ChatIdOf(summary.ConversationId, chats), summary.Title, summary.CreatedAt, summary.LastActivityAt,
            summary.TurnCount,
            summary.Preferences.Think ?? thinkDefault,
            summary.Preferences.Autorun ?? false);

    public static ConversationHistoryEntryDto Entry(ConversationEntry e) =>
        e.Kind == ConversationEntryKind.Checkpoint
            ? new ConversationHistoryEntryDto("checkpoint", e.CreatedAt, CheckpointSummary: e.CheckpointSummary)
            : new ConversationHistoryEntryDto(
                "turn", e.CreatedAt, Turn: Turn(e.Turn!), StartedAt: e.Turn!.StartedAt,
                // The id is what makes a replayed answer ratable, not just a live one.
                TurnId: e.Id,
                Feedback: Feedback(e.Feedback));

    private static TurnFeedbackDto? Feedback(TurnFeedback? f) =>
        f is null ? null : new TurnFeedbackDto(f.Rating.ToString().ToLowerInvariant(), f.Note, f.At);

    private static ConversationTurnDto Turn(ConversationTurnRecord t) =>
        new(
            t.UserPrompt,
            t.Final,
            t.Think,
            t.Thinking,
            [.. t.Tools.Select(c => new ConversationToolDto(c.Name.Name, c.Arguments, c.Summary, c.Card))],
            UsageDto.From(t.Usage),
            t.Outcome.ToString().ToLowerInvariant());
}
