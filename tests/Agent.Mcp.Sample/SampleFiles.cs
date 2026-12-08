using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp.Sample;

/// <summary>
/// The sample's files: the person's recipe notebook, mounted at <c>/notebook</c>. Anyone who uses the agent reads it; a
/// change needs the right to edit the book, and the kitchen's own page is never written.
/// </summary>
public sealed class SampleFiles(SampleWorld world) : IAgentFiles
{
    public ValueTask<FilesReadAnswer> ReadAsync(FilesReadRequest request, ToolContext context)
    {
        if (world.Media.TryGetValue(request.Path, out var media))
            return ValueTask.FromResult(new FilesReadAnswer
            {
                Kind = media.Kind, MimeType = media.MimeType, Size = media.Bytes.Length, Notes = [$"Kept 2026-11-20, Girona."],
            });

        var pages = world.Notebook();
        if (pages.TryGetValue(request.Path, out var page))
        {
            var lines = Lines(page.Text);
            var offset = request.Offset ?? 1;
            var start = offset > 0 ? offset : Math.Max(1, lines.Length + offset + 1);
            var count = Math.Max(0, Math.Min(request.Limit, lines.Length - start + 1));
            return ValueTask.FromResult(new FilesReadAnswer
            {
                Kind = FileKinds.File,
                TotalLines = lines.Length,
                Lines = [.. Enumerable.Range(start, count).Select(n => new FileLine { Number = n, Text = lines[n - 1] })],
                Notes = request.Path == "pancakes.md" ? ["pancakes.md is the recipe as the book prints it."] : null,
            });
        }

        var prefix = request.Path.Length == 0 ? "" : request.Path.TrimEnd('/') + "/";
        var under = pages.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..]).ToList();
        if (under.Count == 0)
            throw new ToolRefusal($"/notebook/{request.Path} is not in the notebook.");

        return ValueTask.FromResult(new FilesReadAnswer
        {
            Kind = FileKinds.Folder,
            Entries =
            [
                .. under.Where(r => r.Contains('/')).Select(r => r[..r.IndexOf('/')]).Distinct()
                    .Select(name => new FolderEntry { Name = name, Folder = true }),
                .. under.Where(r => !r.Contains('/'))
                    .Select(name => new FolderEntry { Name = name, Size = pages[prefix + name].Text.Length }),
            ],
        });
    }

    public ValueTask<FilesContentAnswer> ContentAsync(FilesContentRequest request, ToolContext context) =>
        ValueTask.FromResult(world.Notebook().TryGetValue(request.Path, out var page)
            ? new FilesContentAnswer { Content = page.Text, Version = "v" + page.Version }
            : new FilesContentAnswer { Exists = false });

    public ValueTask<FilesWriteAnswer> WriteAsync(FilesWriteRequest request, ToolContext context)
    {
        context.Require(SampleActions.Edit, "Changing the notebook needs the right to edit the book.");
        if (request.Path == "kitchen.md")
            throw new ToolRefusal("kitchen.md is kept by the kitchen; it is not written.");

        var version = world.WritePage(request.Path, request.Content, request.Version);
        return ValueTask.FromResult(version is null
            ? new FilesWriteAnswer { Conflict = true }
            : new FilesWriteAnswer { Version = "v" + version });
    }

    public ValueTask<FilesGlobAnswer> GlobAsync(FilesGlobRequest request, ToolContext context)
    {
        var name = new Regex("^" + Regex.Escape(request.Pattern).Replace("\\*", "[^/]*", StringComparison.Ordinal) + "$");
        var found = world.Notebook().Keys
            .Where(k => request.Path is null || k.StartsWith(request.Path + "/", StringComparison.Ordinal))
            .Where(k => name.IsMatch(request.Pattern.Contains('/') ? k : k[(k.LastIndexOf('/') + 1)..]))
            .Select(k => new GlobPath { Path = k, Label = k == "kitchen.md" ? "kept by the kitchen" : null })
            .ToList();
        return ValueTask.FromResult(new FilesGlobAnswer { Paths = [.. found.Take(request.Limit)], Truncated = found.Count > request.Limit });
    }

    public ValueTask<FilesGrepAnswer> GrepAsync(FilesGrepRequest request, ToolContext context)
    {
        var regex = new Regex(request.Pattern, request.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        var matches = new List<GrepMatch>();
        var counts = new List<GrepCount>();
        foreach (var (path, page) in world.Notebook().Where(p => request.Path is null || p.Key == request.Path || p.Key.StartsWith(request.Path + "/", StringComparison.Ordinal)))
        {
            var hits = Lines(page.Text).Select((text, i) => new GrepMatch { Path = path, Line = i + 1, Text = text })
                .Where(m => regex.IsMatch(m.Text)).ToList();
            if (hits.Count > 0)
                counts.Add(new GrepCount { Path = path, Count = hits.Count });
            matches.AddRange(request.FilesOnly ? hits.Take(1) : hits);
        }

        return ValueTask.FromResult(new FilesGrepAnswer
        {
            Matches = request.Count ? [] : [.. matches.Take(request.Limit)],
            Counts = request.Count ? counts : null,
            Truncated = !request.Count && matches.Count > request.Limit,
        });
    }

    public ValueTask<FilesBytesAnswer> BytesAsync(FilesBytesRequest request, ToolContext context) =>
        world.Media.TryGetValue(request.Path, out var media) && media.Kind is FileKinds.Picture or FileKinds.Document
            ? ValueTask.FromResult(new FilesBytesAnswer { MimeType = media.MimeType, Data = media.Bytes })
            : throw new ToolRefusal($"/notebook/{request.Path} holds no picture or document.");

    /// <summary>
    /// Every file with its version, a page at a time. The cursor holds the offset of the next page and the paths the mount
    /// held when the pass began, which is how a path that is gone is told.
    /// </summary>
    public ValueTask<FilesChangesAnswer> ChangesAsync(FilesChangesRequest request, ToolContext context)
    {
        var all = world.Notebook()
            .Select(p => new FileChange
            {
                Path = p.Key, Version = "v" + p.Value.Version, Kind = FileKinds.File, MimeType = "text/plain", Size = p.Value.Text.Length,
            })
            .Concat(world.Media.Select(m => new FileChange
            {
                Path = m.Key, Version = $"m{m.Value.Bytes.Length}-{(m.Value.Bytes.Length > 0 ? m.Value.Bytes[^1] : 0)}", Kind = m.Value.Kind,
                MimeType = m.Value.MimeType, Day = "2026-11-20", Place = "Girona", Size = m.Value.Bytes.Length,
            }))
            .OrderBy(c => c.Path, StringComparer.Ordinal).ToList();
        var (offset, known) = request.Since is { } since && since.Split(';', 2) is [var at, var held]
            ? (int.Parse(at, System.Globalization.CultureInfo.InvariantCulture), held.Split('|', StringSplitOptions.RemoveEmptyEntries))
            : (0, []);
        var page = all.Skip(offset).Take(request.Limit).ToList();
        var more = offset + page.Count < all.Count;
        var paths = string.Join('|', all.Select(c => c.Path));
        return ValueTask.FromResult(new FilesChangesAnswer
        {
            Changed = page,
            Removed = [.. known.Except(all.Select(c => c.Path), StringComparer.Ordinal)],
            More = more,
            Cursor = more ? $"{offset + page.Count};{string.Join('|', known)}" : $"0;{paths}",
        });
    }

    private static string[] Lines(string text) =>
        text.Length == 0 ? [] : text.TrimEnd('\n').Split('\n');
}
