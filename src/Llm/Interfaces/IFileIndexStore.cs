using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The index of an agent's indexed mount, under the agent and the person: a row a file, its text with a full-text index
/// over it, and its vectors under the embedding model that made them. The store holds what the harness decides; it reads no
/// file and embeds nothing.
/// </summary>
public interface IFileIndexStore
{
    /// <summary>The cursor the mount last answered, which its next <c>files_changes</c> carries; null before the first.</summary>
    Task<string?> CursorAsync(string person, string agent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings the index up to a page of the mount's changes: each changed file gets its row, a file whose version differs
    /// from its row's is read again (its vectors deleted, its text cleared unless the person wrote it), each removed path
    /// loses its row, and <paramref name="cursor"/>, when given, is kept. Answers how many rows were added or read again and how
    /// many were removed.
    /// </summary>
    Task<(int Changed, int Removed)> ApplyAsync(
        string person, string agent, IReadOnlyList<FileIndexEntry> changed, IReadOnlyList<string> removed, string? cursor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every row of the person's, newest first (by day, rows with none last, then by path). A row's text is left out unless its
    /// kind is one of <paramref name="textOf"/>: a picture's description is short, a document's text is not.
    /// </summary>
    Task<IReadOnlyList<FileIndexEntry>> ListAsync(
        string person, string agent, IReadOnlyCollection<string>? textOf = null, CancellationToken cancellationToken = default);

    Task<FileIndexEntry?> GetAsync(string person, string agent, string path, CancellationToken cancellationToken = default);

    /// <summary>How many rows the person's index holds.</summary>
    Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a row's text, and who wrote it, and with the hash of what is embedded from it (<paramref name="embedHash"/>), and
    /// puts it in the full-text index; false when the row is gone. A null <paramref name="text"/> clears it.
    /// <paramref name="at"/> is when a reader or the person wrote it.
    /// </summary>
    Task<bool> SetTextAsync(
        string person, string agent, string path, string? text, string? by, string? model, string? embedHash,
        DateTimeOffset? at = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Has a file read again: its text is cleared and its readers' vectors of the text are dropped. A row whose text the person
    /// wrote is left alone unless <paramref name="includingPerson"/>. A null <paramref name="path"/> is every row of the person's.
    /// Answers how many rows it cleared.
    /// </summary>
    Task<int> ResetTextAsync(string person, string agent, string? path, bool includingPerson, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks that a file could not be read or embedded at <paramref name="version"/>, so the passes leave it until it changes
    /// or is asked for again; false when the row is gone.
    /// </summary>
    Task<bool> MarkFailedAsync(string person, string agent, string path, string version, CancellationToken cancellationToken = default);

    /// <summary>Keeps a vector of a row, one per row, kind and model; false when the row is gone.</summary>
    Task<bool> SetVectorAsync(string person, string agent, string path, string vectorKind, FileVector vector, CancellationToken cancellationToken = default);

    /// <summary>The vectors of <paramref name="vectorKind"/> the model made, with the hash of what each was made from.</summary>
    Task<IReadOnlyList<FileVector>> VectorsAsync(
        string person, string agent, string vectorKind, string model, CancellationToken cancellationToken = default);

    /// <summary>The hash each row's vector of <paramref name="vectorKind"/> under the model was made from, without the vectors.</summary>
    Task<IReadOnlyDictionary<string, string>> VectorHashesAsync(
        string person, string agent, string vectorKind, string model, CancellationToken cancellationToken = default);

    /// <summary>
    /// The paths of the rows whose file name or text holds any of <paramref name="words"/> (each as a prefix), best first, at
    /// most <paramref name="limit"/>. Every word counts, numbers included.
    /// </summary>
    Task<IReadOnlyList<string>> SearchAsync(
        string person, string agent, IReadOnlyList<string> words, int limit, CancellationToken cancellationToken = default);

    /// <summary>Deletes every row, vector and the cursor of the person's index; answers how many rows it held.</summary>
    Task<int> DeleteAllAsync(string person, string agent, CancellationToken cancellationToken = default);
}

/// <summary>The kinds of vector a row holds.</summary>
public static class FileVectorKinds
{
    /// <summary>The picture's own vector, made from its bytes.</summary>
    public const string Picture = "picture";

    /// <summary>The vector of the row's name and text.</summary>
    public const string Text = "text";
}
