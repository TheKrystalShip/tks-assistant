using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// A mount whose text comes back with the hidden values marked, before a long line is cut or a page made of it. What a change is
/// made against, and what it writes, is the file's own text; the diff the person is shown is marked as every other text is.
/// </summary>
internal sealed class SecretMount(IFileMount inner, SecretSet secrets) : IFileMount
{
    public string Path => inner.Path;

    public string About => inner.About;

    public bool Writable => inner.Writable;

    public async Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken)
    {
        var read = await inner.ReadAsync(inside, offset, limit, cancellationToken);
        return read.IsFailure
            ? read
            : Result.Success(read.Value! with { Lines = [.. read.Value!.Lines.Select(l => l with { Text = secrets.Hide(l.Text) })] });
    }

    public Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken) =>
        inner.GlobAsync(pattern, inside, limit, cancellationToken);

    public async Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken)
    {
        var found = await inner.GrepAsync(query, cancellationToken);
        return found.IsFailure
            ? found
            : Result.Success(found.Value! with { Matches = [.. found.Value!.Matches.Select(m => m with { Text = secrets.Hide(m.Text) })] });
    }

    public Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken) =>
        inner.ContentAsync(inside, cancellationToken);

    public Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken) =>
        inner.WriteAsync(write with { Ask = write.Ask with { Edit = Hidden(write.Ask.Edit, secrets) } }, cancellationToken);

    /// <summary>The change as a person is shown it, the hidden values on both sides marked.</summary>
    public static ChangeEdit Hidden(ChangeEdit edit, SecretSet secrets) =>
        edit with { Before = secrets.Hide(edit.Before), After = secrets.Hide(edit.After) };
}
