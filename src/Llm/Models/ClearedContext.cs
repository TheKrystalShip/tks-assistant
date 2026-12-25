namespace TheKrystalShip.Llm.Models;

/// <summary>
/// What of a conversation no longer stands whole in what the model reads: the tool results replaced with a line, and the
/// pictures of the person's messages that are no longer shown. The record keeps all of it, and <c>read</c> opens it.
/// </summary>
/// <param name="Results">The results, each with the text that stands in its place.</param>
/// <param name="Pictures">The ids of the attachments whose pictures are no longer shown (<see cref="LlmImage.Attachment"/>).</param>
public sealed record ClearedContext(IReadOnlyList<ClearedResult> Results, IReadOnlyList<string> Pictures)
{
    /// <summary>Nothing was taken out.</summary>
    public static ClearedContext Nothing { get; } = new([], []);

    /// <summary>Whether nothing was taken out.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Results.Count == 0 && Pictures.Count == 0;

    /// <summary>What both took out, <paramref name="later"/> after this.</summary>
    public ClearedContext With(ClearedContext later) =>
        IsEmpty ? later : later.IsEmpty ? this : new([.. Results, .. later.Results], [.. Pictures, .. later.Pictures]);
}

/// <summary>A tool result that stands as something shorter.</summary>
/// <param name="CallId">The id of its call.</param>
/// <param name="Characters">
/// The length of the result it stands for. A call id can be given again once the call that had it is no longer replayed, and a
/// result of another length is another result.
/// </param>
/// <param name="Stands">The text the model reads in its place.</param>
public sealed record ClearedResult(string CallId, int Characters, string Stands);
