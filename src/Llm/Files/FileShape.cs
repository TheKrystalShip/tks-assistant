using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// What the file tools write, the same for every mount: a read's heading, numbered lines and continue note, a folder's
/// listing, grep's lines, glob's list, and a mount's notes under them. The model has read these shapes in the harnesses
/// it was trained with, so it reads ours alike.
/// </summary>
public static class FileShape
{
    /// <summary>The most lines one read returns, and its default.</summary>
    public const int MaxLines = 2000;

    /// <summary>The most characters of a read's or a grep's result the model is shown.</summary>
    public const int ResultChars = 16000;

    /// <summary>The most characters of a glob's result the model is shown.</summary>
    public const int GlobResultChars = 10000;

    /// <summary>
    /// The most characters of numbered lines or grep lines one result holds: the result's limit, less room for the heading,
    /// the quoting and the notes, so a page is never cut and the offset it names is the way on.
    /// </summary>
    public const int PageChars = ResultChars - 1000;

    /// <summary>The most matching lines one grep answers, over every mount it searches.</summary>
    public const int MaxMatches = 200;

    /// <summary>The most characters of one line grep prints: a longer one is shown around its match.</summary>
    public const int GrepLineChars = 4000;

    /// <summary>The most paths one glob answers.</summary>
    public const int MaxPaths = 200;

    /// <summary><paramref name="text"/> inside the element that marks what a tool quotes from outside, its closing tag escaped so the text cannot end it.</summary>
    public static string Quoted(string source, string text) =>
        $"<quoted source=\"{source.Replace("\"", "'", StringComparison.Ordinal)}\">\n"
        + text.Replace("</quoted", "<\\/quoted", StringComparison.OrdinalIgnoreCase)
        + "\n</quoted>";

    /// <summary>
    /// The lines of <paramref name="view"/> that fit one page, numbered, under the heading
    /// <c>path (lines a-b of n)</c>, <paramref name="path"/> being the file's whole path. A window read forwards keeps its
    /// first lines and ends with the offset after its last when more follows; one read from the end
    /// (<paramref name="fromEnd"/>) keeps its last lines. <paramref name="offset"/> is the first line asked for, which a
    /// file with nothing from there on names.
    /// </summary>
    public static string Page(string path, FileView view, int offset, bool fromEnd)
    {
        if (view.TotalLines == 0)
            return $"{path} is empty.";
        if (view.Lines.Count == 0)
            return $"{path} has {Number(view.TotalLines, "line")}; there is nothing from line {offset} on.";

        var kept = Kept(view, fromEnd);
        int first = kept[0].Number, last = kept[^1].Number;
        var numbered = string.Join('\n', kept.Select(l => $"{l.Number}: {l.Text}"));
        // A line longer than a page is cut to it, which nothing else in the page shows.
        var whole = view.Lines.First(l => l.Number == kept[0].Number).Text.Length;
        var more = (whole > PageChars ? $"\n[Line {first} is cut: its first {PageChars} of {whole} characters are shown. grep shows the part around a match.]" : "")
            + (last < view.TotalLines ? $"\n[More lines: continue with offset={last + 1}]" : "");
        return $"{path} (lines {first}-{last} of {view.TotalLines})\n{Quoted(path, numbered)}{more}";
    }

    /// <summary>
    /// How many of a document's pages the lines <see cref="Page"/> shows of <paramref name="view"/> reach into: each page
    /// whose heading line it shows, and the page its first line continues when that is no heading.
    /// </summary>
    public static int PagesShown(FileView view, bool fromEnd)
    {
        if (view.Lines.Count == 0)
            return 0;
        var kept = Kept(view, fromEnd);
        var headings = kept.Count(l => Models.DocumentText.IsPageLine(l.Text));
        return Models.DocumentText.IsPageLine(kept[0].Text) ? headings : headings + 1;
    }

    // The lines of a window that fit one page, in the file's order: its first lines, or its last read from the end.
    private static List<NumberedLine> Kept(FileView view, bool fromEnd)
    {
        IEnumerable<NumberedLine> order = fromEnd ? view.Lines.Reverse() : view.Lines;
        var kept = new List<NumberedLine>();
        var used = 0;
        foreach (var line in order)
        {
            var length = line.Number.ToString(CultureInfo.InvariantCulture).Length + line.Text.Length + 3;
            // The first line of a page is always shown, cut to the page when it is longer.
            if (kept.Count > 0 && used + length > PageChars)
                break;

            kept.Add(line.Text.Length > PageChars ? line with { Text = line.Text[..PageChars] } : line);
            used += length;
        }

        if (fromEnd)
            kept.Reverse();
        return kept;
    }

    /// <summary>A picture's heading: its whole path, what it is and its size, and that it is attached after the result.</summary>
    public static string Picture(string path, Models.LlmImage picture) =>
        $"{path} is a picture ({picture.MimeType}, {Bytes(picture.Size)}), attached below for this turn.";

    /// <summary>A folder's entries, one a line: folders first, ending in <c>/</c>, then files with their sizes.</summary>
    public static string Listing(string folder, IReadOnlyList<FolderItem> entries)
    {
        var shown = folder.EndsWith('/') ? folder : folder + "/";
        if (entries.Count == 0)
            return $"{shown} is empty.";

        var text = new StringBuilder(shown).Append('\n');
        foreach (var entry in entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Name, NaturalOrder.Instance))
        {
            text.Append(entry.Name);
            if (entry.Folder)
                text.Append('/');
            else if (entry.Size is { } size)
                text.Append("  ").Append(Bytes(size));
            if (entry.Label is { Length: > 0 } label)
                text.Append(" (").Append(label).Append(')');
            text.Append('\n');
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// grep's answer under a heading: <c>path:N:line</c> for a match, <c>path-N-line</c> for context, <c>--</c> between
    /// groups that do not touch; or the counts for <c>-c</c>, or the files for <c>-l</c>. Paths are whole. Answers the
    /// text and the line a surface shows beside the call.
    /// </summary>
    public static (string Text, string Outcome) Grep(string where, GrepQuery query, GrepFound found, IReadOnlyList<string> notes)
    {
        var after = (found.Truncated
                ? $"\nStopped at {Number(query.Limit, "matching line")}; more match. Narrow the pattern or the path."
                : "")
            + (found.Incomplete ? "\nThe search stopped before every file was read, so a match may be missing: search a smaller path." : "")
            + Notes(notes);

        // A search of some files alone names them, so nothing matching is not read as nothing in any file.
        var none = $"no line matches{(query.Include is { } include ? $" in the files named {include}" : "")}.";
        if (query.Count)
        {
            var counts = found.Counts ?? [];
            if (counts.Count == 0)
                return ($"grep -c in {where}: {none}{after}", "no match");
            return ($"grep -c in {where}:\n{string.Join('\n', counts.Select(c => $"{c.Path}:{c.Count}"))}{after}",
                Number(counts.Sum(c => c.Count), "matching line"));
        }

        if (found.Matches.Count == 0)
            return ($"grep in {where}: {none}{after}", "no match");

        if (query.FilesOnly)
        {
            string[] files = [.. found.Matches.Select(m => m.Path).Distinct(StringComparer.Ordinal)];
            return ($"grep -l in {where}:\n{string.Join('\n', files)}{after}", Number(files.Length, "file"));
        }

        var output = new StringBuilder();
        string? lastPath = null;
        var lastLine = 0;
        var grouped = query.Before > 0 || query.After > 0;
        var cut = false;
        foreach (var hit in found.Matches)
        {
            var separator = grouped && lastPath is not null && (hit.Path != lastPath || hit.Line != lastLine + 1) ? "--\n" : "";
            var mark = hit.Context ? '-' : ':';
            var line = $"{separator}{hit.Path}{mark}{hit.Line}{mark}{Around(hit.Text, query)}\n";
            if (output.Length + line.Length > PageChars)
            {
                cut = true;
                break;
            }

            output.Append(line);
            lastPath = hit.Path;
            lastLine = hit.Line;
        }

        var matching = found.Matches.Count(m => !m.Context);
        var fileCount = found.Matches.Select(m => m.Path).Distinct(StringComparer.Ordinal).Count();
        var heading = $"grep in {where}: {Number(matching, "matching line")} in {Number(fileCount, "file")}"
            + (cut ? $", shown up to {lastPath}:{lastLine}" : "") + ".";
        var rest = cut ? "\nThe rest did not fit: narrow the pattern or the path." : "";
        return ($"{heading}\n{Quoted("grep", output.ToString().TrimEnd())}{rest}{after}", Number(matching, "matching line"));
    }

    // A line as grep prints it: whole, or, longer than GrepLineChars, the part around its first match.
    private static string Around(string line, GrepQuery query)
    {
        if (line.Length <= GrepLineChars)
            return line;

        var at = 0;
        try
        {
            var match = Regex.Match(
                line, query.Pattern, (query.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            at = match.Success ? match.Index : 0;
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            // The mount matched it by an engine of its own; the line's start is shown.
        }

        var from = Math.Clamp(at - GrepLineChars / 4, 0, line.Length - GrepLineChars);
        return $"{(from > 0 ? "…" : "")}{line.Substring(from, GrepLineChars)}{(from + GrepLineChars < line.Length ? "…" : "")} [cut from a line of {line.Length} characters]";
    }

    /// <summary>
    /// glob's answer: one path a line, a label beside it in brackets, or <c>No files found</c> and <paramref name="where"/>
    /// it looked; then the notes.
    /// </summary>
    public static (string Text, string Outcome) Glob(string where, IReadOnlyList<FoundPath> paths, bool truncated, IReadOnlyList<string> notes)
    {
        var after = (truncated ? "\nMore files match than are listed: narrow the pattern or the path." : "") + Notes(notes);
        if (paths.Count == 0)
            return ($"No files found under {where}.{after}", "no match");

        var lines = paths.Select(p => p.Label is { Length: > 0 } label ? $"{p.Path} ({label})" : p.Path);
        return (string.Join('\n', lines) + after, Number(paths.Count, "file"));
    }

    /// <summary>Notes under an answer, one a line, each said once.</summary>
    public static string Notes(IEnumerable<string>? notes) =>
        string.Concat((notes ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.Ordinal)
            .Select(n => "\n" + n));

    /// <summary>A size in bytes as a person reads it: <c>812 B</c>, <c>4.2 KB</c>, <c>1.3 MB</c>.</summary>
    public static string Bytes(long bytes)
    {
        double b = bytes;
        return b >= 1024L * 1024 * 1024 ? string.Create(CultureInfo.InvariantCulture, $"{b / (1024.0 * 1024 * 1024):0.#} GB")
            : b >= 1024 * 1024 ? string.Create(CultureInfo.InvariantCulture, $"{b / (1024.0 * 1024):0.#} MB")
            : b >= 1024 ? string.Create(CultureInfo.InvariantCulture, $"{b / 1024.0:0.#} KB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    /// <summary>How many lines <paramref name="text"/> holds, as a read numbers them.</summary>
    public static int Lines(string text) =>
        text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);

    /// <summary>The lines of <paramref name="text"/>, as a read numbers them: a final line break ends the last line and adds none.</summary>
    public static IReadOnlyList<string> SplitLines(string text)
    {
        if (text.Length == 0)
            return [];
        var lines = text.Split('\n');
        var count = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        var result = new string[count];
        for (var i = 0; i < count; i++)
            result[i] = lines[i].TrimEnd('\r');
        return result;
    }

    /// <summary><paramref name="count"/> and the noun, plural when it is not one: <c>1 line</c>, <c>3 lines</c>.</summary>
    public static string Number(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count.ToString(CultureInfo.InvariantCulture)} {noun}s";

    /// <summary>Text a one-line summary quotes, line breaks written as <c>\n</c> and cut when long.</summary>
    public static string Inline(string text, int chars = 160)
    {
        var flat = text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        return flat.Length <= chars ? flat : flat[..chars] + "…";
    }

    /// <summary>Names in the order a person counts them: <c>tc_2</c> before <c>tc_10</c>, case aside.</summary>
    private sealed class NaturalOrder : IComparer<string>
    {
        public static readonly NaturalOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= "";
            y ??= "";
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    int si = i, sj = j;
                    while (i < x.Length && char.IsAsciiDigit(x[i]))
                        i++;
                    while (j < y.Length && char.IsAsciiDigit(y[j]))
                        j++;
                    var a = x[si..i].TrimStart('0');
                    var b = y[sj..j].TrimStart('0');
                    var byLength = a.Length.CompareTo(b.Length);
                    if (byLength != 0)
                        return byLength;
                    var byDigits = string.CompareOrdinal(a, b);
                    if (byDigits != 0)
                        return byDigits;
                    continue;
                }

                var byChar = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j]));
                if (byChar != 0)
                    return byChar;
                i++;
                j++;
            }

            var byRest = (x.Length - i).CompareTo(y.Length - j);
            return byRest != 0 ? byRest : string.CompareOrdinal(x, y);
        }
    }
}
