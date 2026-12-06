namespace TheKrystalShip.Llm.Models;

/// <summary>
/// Where a memory line came from: the message of the person, the assistant's answer the person kept, or the tool result,
/// that shows what the line says.
/// Provenance only; a surface draws it ("From your message at 8:04 PM") and nothing reads a memory back through it.
/// </summary>
/// <param name="Kind"><see cref="Message"/>, <see cref="Answer"/> or <see cref="Result"/>.</param>
/// <param name="At">When the message was sent, or the answer or the result was written.</param>
/// <param name="RecordId">
/// The history entry that holds it (<see cref="ConversationEntry.Id"/>); null when the source is the turn still running,
/// which has no entry yet.
/// </param>
/// <param name="MessageId">The id the message was sent with, when it had one.</param>
/// <param name="Title">What a surface calls a result's call (the tool's title, or its name); null on a message.</param>
public sealed record MemorySource(string Kind, DateTimeOffset At, long? RecordId = null, string? MessageId = null, string? Title = null)
{
    /// <summary>A message of the person.</summary>
    public const string Message = "message";

    /// <summary>The assistant's answer, kept by the person.</summary>
    public const string Answer = "answer";

    /// <summary>The result of a tool call.</summary>
    public const string Result = "result";
}

/// <summary>One line a memory review wrote or removed, with where it came from when it is a written one.</summary>
public sealed record ReviewedMemory(string Text, MemorySource? Source = null, string Key = "");

/// <summary>
/// What one memory review of a conversation did, recorded in the conversation's log whether it wrote anything or
/// not: the last record marks where the next count of turns starts.
/// </summary>
public sealed record MemoryReviewRecord(
    DateTimeOffset At, IReadOnlyList<ReviewedMemory> Remembered, IReadOnlyList<ReviewedMemory> Forgotten);
