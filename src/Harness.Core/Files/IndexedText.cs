using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// What the index holds of the text of an indexed mount's pictures and documents, read as files so <c>grep</c> searches
/// it as it searches the mount's own text: a document's own text, and a picture's description with the line marked as the
/// words of whoever wrote it.
/// </summary>
internal sealed class IndexedText(MountIndex index, ItemOwner owner)
{
    /// <summary>What marks a line of a description the image reader wrote.</summary>
    internal const string ReaderMark = "[the image reader's words about the picture] ";

    /// <summary>What marks a line of a description the person wrote.</summary>
    internal const string PersonMark = "[the person's words about the picture] ";

    /// <summary>The lines of the index's text that match <paramref name="query"/>, with paths relative to the mount.</summary>
    public async Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken)
    {
        var rows = index.Texts(owner).ToDictionary(r => r.Path, StringComparer.Ordinal);
        var mount = new TextMount("/", "", _ => Task.FromResult<IReadOnlyList<TextFile>>(
            [.. rows.Values.Select(r => new TextFile(r.Path, r.Text, r.Text.Length))]));
        var found = await mount.GrepAsync(query, cancellationToken);
        if (found.IsFailure)
            return found;

        string? Mark(string path) => rows.TryGetValue(path, out var row)
            ? row.TextBy switch { FileTextSources.Reader => ReaderMark, FileTextSources.Person => PersonMark, _ => null }
            : null;
        var value = found.Value!;
        // A document is not text a mount "skips": what was not searched here is the mount's own matter.
        return Result.Success(value with
        {
            Matches = [.. value.Matches.Select(m => Mark(m.Path) is { } mark ? m with { Text = mark + m.Text } : m)],
            Notes = null,
        });
    }

    /// <summary>A picture's description as the model is told of it beside the picture; null when it has none.</summary>
    public Task<string?> DescriptionAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(index.Description(owner, path) is { } row ? Told(row) : null);

    private static string Told(MountText row)
    {
        var by = row.TextBy == FileTextSources.Person ? "the person's own words" : "the image reader's words";
        var text = row.Text.Length > DescriptionChars ? row.Text[..DescriptionChars].TrimEnd() + "…" : row.Text;
        return $"Its description, {by} about it: {text.Replace("\n", " ", StringComparison.Ordinal)}";
    }

    private const int DescriptionChars = 600;
}
