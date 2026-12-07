using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// A file of a <see cref="TextMount"/>: its path relative to the mount, its text, or why it has none a read can show.
/// </summary>
/// <param name="Path">The path, relative to the mount: <c>notes.txt</c>, <c>restore-backup/SKILL.md</c>.</param>
/// <param name="Text">The file's text; null for a file that is not text.</param>
/// <param name="Size">The file's size in bytes.</param>
/// <param name="Label">A few words a listing and a glob print beside the path; null prints none.</param>
/// <param name="NotText">What a file without text is, as a refusal names it: <c>a PDF that cannot be read</c>.</param>
/// <param name="Picture">The picture a file without text is, which a read shows the model; null for any other file.</param>
public sealed record TextFile(string Path, string? Text, long Size, string? Label = null, string? NotText = null, LlmImage? Picture = null);

/// <summary>
/// A read-only mount over files the process holds as text: the conversation's attachments and tool results, the agent's
/// skills. Its folders are the paths' own. It reads, globs and greps in process, newest first in the order the files are
/// given.
/// </summary>
public sealed class TextMount(string path, string about, Func<CancellationToken, Task<IReadOnlyList<TextFile>>> files) : IFileMount
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    public string Path { get; } = path;

    public string About { get; } = about;

    public bool Writable => false;

    public async Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken)
    {
        var all = await files(cancellationToken);
        inside = inside.Trim('/');
        if (Find(all, inside) is { } file)
        {
            if (file.Picture is { } picture)
                return Result.Success(new FileView { Picture = picture });
            if (file.Text is null)
                return Result.Failure<FileView>($"{Shown(file.Path)} is {file.NotText ?? "not text"}, which read does not show.");

            var lines = FileShape.SplitLines(file.Text);
            var start = offset > 0 ? offset : Math.Max(1, lines.Count + offset + 1);
            var count = Math.Max(0, Math.Min(limit, lines.Count - start + 1));
            return Result.Success(new FileView
            {
                TotalLines = lines.Count,
                Lines = [.. Enumerable.Range(start, count).Select(n => new NumberedLine(n, lines[n - 1]))],
            });
        }

        var under = Under(all, inside).ToList();
        if (inside.Length > 0 && under.Count == 0)
            return Result.Failure<FileView>(NotFound(all, inside));

        var entries = new List<FolderItem>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rest, entry) in under)
        {
            var slash = rest.IndexOf('/');
            if (slash < 0)
                entries.Add(new FolderItem(rest, false, entry.Size, entry.Label));
            else if (folders.Add(rest[..slash]))
                entries.Add(new FolderItem(rest[..slash], true));
        }

        return Result.Success(new FileView { Folder = true, Entries = entries });
    }

    public async Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken)
    {
        var all = await files(cancellationToken);
        inside = inside.Trim('/');
        if (inside.Length > 0 && Find(all, inside) is not null)
            return Result.Failure<GlobFound>($"{Shown(inside)} is a file; glob searches a folder.");

        var under = Under(all, inside).ToList();
        if (inside.Length > 0 && under.Count == 0)
            return Result.Failure<GlobFound>(NotFound(all, inside));

        var regex = FileGlob.ToRegex(pattern);
        var found = under.Where(u => FileGlob.Matches(regex, pattern, u.Remainder)).Select(u => new FoundPath(u.File.Path, u.File.Label)).ToList();
        return Result.Success(new GlobFound([.. found.Take(limit)], found.Count > limit));
    }

    public async Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken)
    {
        var all = await files(cancellationToken);
        var inside = query.Inside.Trim('/');
        Regex regex;
        try
        {
            regex = new Regex(query.Pattern, (query.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (ArgumentException ex)
        {
            return Result.Failure<GrepFound>($"The pattern is not a regular expression: {ex.Message}");
        }

        List<TextFile> searched;
        if (Find(all, inside) is { } single)
            searched = [single];
        else
        {
            var under = Under(all, inside).Select(u => u.File).ToList();
            if (inside.Length > 0 && under.Count == 0)
                return Result.Failure<GrepFound>(NotFound(all, inside));
            var include = string.IsNullOrWhiteSpace(query.Include) ? null : FileGlob.ToRegex(query.Include.Trim());
            searched = [.. under.Where(f => include is null || FileGlob.Matches(include, query.Include!.Trim(), f.Path))];
        }

        var hits = new List<GrepHit>();
        var counts = new List<GrepTally>();
        var skipped = new List<string>();
        var matching = 0;
        var truncated = false;
        var incomplete = false;
        foreach (var file in searched)
        {
            if (file.Text is null)
            {
                skipped.Add(Shown(file.Path));
                continue;
            }

            try
            {
                var (fileHits, fileMatches, more) = Search(file, regex, query, query.Count ? int.MaxValue : query.Limit - matching);
                if (query.Count)
                {
                    if (fileMatches > 0)
                        counts.Add(new GrepTally(file.Path, fileMatches));
                    continue;
                }

                hits.AddRange(fileHits);
                matching += fileMatches;
                if (more)
                {
                    truncated = true;
                    break;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                incomplete = true;
            }
        }

        IReadOnlyList<string> notes = skipped.Count == 0 ? [] : [$"Not searched, not text: {string.Join(", ", skipped)}."];
        return Result.Success(new GrepFound(hits, query.Count ? counts : null, truncated, incomplete, notes));
    }

    public async Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken)
    {
        var all = await files(cancellationToken);
        inside = inside.Trim('/');
        if (Find(all, inside) is not { } file)
            return Result.Failure<FileContent>(NotFound(all, inside));
        return file.Text is null
            ? Result.Failure<FileContent>($"{Shown(file.Path)} is {file.NotText ?? "not text"}.")
            : Result.Success(new FileContent(file.Text, null));
    }

    public Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Failure<FileWritten>($"{Path} is read-only."));

    /// <summary>
    /// The lines of <paramref name="file"/> grep prints for <paramref name="query"/>, up to <paramref name="room"/>
    /// matching lines, how many matched, and whether one more matched past the room.
    /// </summary>
    private static (List<GrepHit> Hits, int Matches, bool More) Search(TextFile file, Regex regex, GrepQuery query, int room)
    {
        var lines = FileShape.SplitLines(file.Text!);
        var hits = new List<GrepHit>();
        var matches = 0;
        var printed = 0;
        var after = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var number = i + 1;
            if (regex.IsMatch(lines[i]))
            {
                if (matches >= room)
                    return (hits, matches, true);

                matches++;
                if (query.FilesOnly)
                    return ([new GrepHit(file.Path, number, lines[i])], 1, false);

                for (var b = Math.Max(printed + 1, number - query.Before); b < number; b++)
                    hits.Add(new GrepHit(file.Path, b, lines[b - 1], Context: true));
                hits.Add(new GrepHit(file.Path, number, lines[i]));
                printed = number;
                after = query.After;
                continue;
            }

            if (after > 0)
            {
                hits.Add(new GrepHit(file.Path, number, lines[i], Context: true));
                printed = number;
                after--;
            }
        }

        return (hits, matches, false);
    }

    private static TextFile? Find(IReadOnlyList<TextFile> all, string inside) =>
        inside.Length == 0
            ? null
            : all.FirstOrDefault(f => string.Equals(f.Path, inside, StringComparison.Ordinal))
              ?? all.FirstOrDefault(f => string.Equals(f.Path, inside, StringComparison.OrdinalIgnoreCase));

    /// <summary>The files under the folder <paramref name="inside"/>, each with its path from there.</summary>
    private static IEnumerable<(string Remainder, TextFile File)> Under(IReadOnlyList<TextFile> all, string inside)
    {
        var prefix = inside.Length == 0 ? "" : inside + "/";
        foreach (var file in all)
            if (file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                yield return (file.Path[prefix.Length..], file);
    }

    private string Shown(string inside) => inside.Length == 0 ? Path : $"{Path}/{inside}";

    /// <summary>That <paramref name="inside"/> does not exist, with the paths beside it that are close to it.</summary>
    private string NotFound(IReadOnlyList<TextFile> all, string inside)
    {
        var slash = inside.LastIndexOf('/');
        var parent = slash > 0 ? inside[..slash] : "";
        var leaf = inside[(slash + 1)..];
        var siblings = Under(all, parent)
            .Select(u => u.Remainder.Contains('/') ? u.Remainder[..u.Remainder.IndexOf('/')] + "/" : u.Remainder)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (siblings.Count == 0)
            return $"{Shown(inside)} does not exist, and {Shown(parent)} holds nothing.";

        string In(string name) => Shown(parent.Length == 0 ? name : $"{parent}/{name}");
        var close = siblings
            .Where(s => leaf.Length > 0 && (s.TrimEnd('/').Contains(leaf, StringComparison.OrdinalIgnoreCase)
                || leaf.Contains(s.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                || Distance(s.TrimEnd('/').ToLowerInvariant(), leaf.ToLowerInvariant()) <= 3))
            .Take(6)
            .Select(In)
            .ToList();
        return close.Count > 0
            ? $"{Shown(inside)} does not exist. Closest paths that do: {string.Join(", ", close)}."
            : $"{Shown(inside)} does not exist. In {Shown(parent)}/: {string.Join(", ", siblings.Take(8))}.";
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
