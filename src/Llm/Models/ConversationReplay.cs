namespace TheKrystalShip.Llm.Models;

/// <summary>
/// What a conversation replays to the model: the latest checkpoint's summary and the turns that follow
/// it in the model's context, oldest first. The turns are the checkpoint's verbatim tail (turns older
/// than the checkpoint that it keeps) and every turn appended after it.
/// </summary>
/// <param name="Summary">The checkpoint summary, or <c>null</c> when there is none or it carries nothing.</param>
/// <param name="Turns">The replayed turn entries, each carrying its durable id.</param>
public sealed record ConversationReplay(string? Summary, IReadOnlyList<ConversationEntry> Turns)
{
    /// <summary>What the turns replay without, since the latest checkpoint; a checkpoint's own tail replays whole.</summary>
    public ClearedContext Cleared { get; init; } = ClearedContext.Nothing;

    /// <summary>A conversation with nothing to replay.</summary>
    public static ConversationReplay Empty { get; } = new(null, []);
}
