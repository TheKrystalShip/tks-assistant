namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A turn of a past conversation a turn was shown, or drew on, as the log names it: what it says is read from its own
/// conversation, so nothing of it is copied and it says what stands there when it is read.
/// </summary>
/// <param name="ConversationId">The conversation that holds it, by its key in the store.</param>
/// <param name="RecordId">The turn's entry (<see cref="ConversationEntry.Id"/>).</param>
/// <param name="At">When the turn began.</param>
public sealed record PastTurnRecord(string ConversationId, long RecordId, DateTimeOffset At);

/// <summary>One turn of a conversation's own log, with the calls and the steered messages its steps recorded.</summary>
/// <param name="Id">The entry of the turn's end; of its start while it runs.</param>
/// <param name="Ended">Whether the turn has ended.</param>
/// <param name="Turn">The turn.</param>
public sealed record LoggedTurn(long Id, bool Ended, ConversationTurnRecord Turn);
