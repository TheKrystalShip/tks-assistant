using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// The five file tools every assistant offers, in the shapes the open harnesses share (Hermes, OpenCode, Pi):
/// <c>read</c>, <c>write</c>, <c>edit</c>, <c>grep</c> and <c>glob</c>, over one file space of mounts. The tools own the
/// shape: the arguments, the output (<see cref="FileShape"/>), the limits, the edit's uniqueness rule and the change a
/// write hands its mount to ask about and make. A mount owns its storage (<see cref="IFileMount"/>).
/// </summary>
/// <remarks>
/// A path resolves to the mount with the longest matching prefix. <c>/</c> lists the mounts, a folder above some of them
/// lists those, and a path outside every mount fails naming them. Scope is the path, never an extra argument.
/// </remarks>
public static class FileTools
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Edit = "edit";
    public const string Grep = "grep";
    public const string Glob = "glob";

    /// <summary>The mount of the conversation's tool results, whole, by call id, which the loop answers.</summary>
    public const string ResultsPath = "/conversation/results";

    /// <summary>The mount of the files the person attached to the conversation.</summary>
    public const string AttachmentsPath = "/conversation/attachments";

    /// <summary>What a read's outcome starts with when it read a document's text: <c>PDF, 3 pages</c>, the pages it gave.</summary>
    public const string DocumentOutcome = "PDF, ";

    /// <summary>A read's outcome when it showed a picture.</summary>
    public const string PictureOutcome = "picture";

    /// <summary>The mount of the agent's skills.</summary>
    public const string SkillsPath = "/skills";

    /// <summary>What the results mount holds, as the listing of <c>/</c> says.</summary>
    public const string ResultsAbout = "every tool result of this conversation, whole, by its call id";

    /// <summary>The most characters of one side of a change's diff; a longer file shows the region the change touches.</summary>
    public const int MaxDiffChars = 256 * 1024;

    private const int MaxContext = 50;

    /// <summary>Whether <paramref name="tool"/> is one of the file tools.</summary>
    public static bool Handles(string tool) => tool is Read or Write or Edit or Grep or Glob;

    /// <summary>The path of the result of call <paramref name="callId"/>.</summary>
    public static string ResultPath(string callId) => $"{ResultsPath}/{callId}";

    /// <summary>
    /// The tools as the model is offered them, naming <paramref name="mounts"/> (the paths of every mount, in order) and
    /// offering <c>write</c> and <c>edit</c> only when some of them are <paramref name="writable"/>.
    /// </summary>
    public static IReadOnlyList<LlmToolDefinition> Definitions(IReadOnlyList<string> mounts, IReadOnlyList<string> writable)
    {
        var under = $"The files are under {Join(mounts)}; read / says what each holds.";
        var tools = new List<LlmToolDefinition>
        {
            new(new Tool(Read),
                $"Read a file, or list a folder. {under}\n"
                + $"- A file comes back as \"N: text\" lines from offset (1-based), up to limit lines (default {FileShape.MaxLines}). When more follows, the last line names the next offset.\n"
                + "- A negative offset reads the end: offset=-100 is the last 100 lines.\n"
                + "- A picture is shown to you for this turn.\n"
                + "- A folder lists its entries, folders ending in \"/\", files with sizes.\n"
                + "- To find a file by name, use glob; to find text inside files, grep.",
                [
                    new LlmToolParameter("path", "The file or folder, such as /conversation/attachments/notes.txt."),
                    new LlmToolParameter("offset", "The first line to read, from 1. Negative counts from the end: -100 is the last 100 lines.", Required: false, Type: "integer"),
                    new LlmToolParameter("limit", $"How many lines to read. Default {FileShape.MaxLines}.", Required: false, Type: "integer"),
                ])
            {
                ResultLimit = FileShape.ResultChars,
                Title = "Read {path}",
                Kind = ToolKinds.Read,
            },
        };

        if (writable.Count > 0)
        {
            var changes = $"Files under {Join(writable)} can be changed; the person is shown the change and asked first.";
            tools.Add(new LlmToolDefinition(new Tool(Write),
                $"Write a whole file: content replaces everything it held, and a file that does not exist is made. {changes}\n"
                + "- content is the whole file as it is to be written.\n"
                + "- For a change to part of a file, use edit.",
                [
                    new LlmToolParameter("path", "The file."),
                    new LlmToolParameter("content", "The whole content of the file."),
                ])
            {
                Title = "Write {path}",
                Kind = ToolKinds.Write,
            });
            tools.Add(new LlmToolDefinition(new Tool(Edit),
                $"Replace exact text in a file. {changes}\n"
                + "- old_string is copied exactly from what read showed, line numbers left out. It must appear exactly once in the file, unless replace_all is set: include a surrounding line to make it unique.\n"
                + "- new_string replaces it. The rest of the file is kept byte for byte.\n"
                + "- replace_all: replace every place old_string appears.",
                [
                    new LlmToolParameter("path", "The file."),
                    new LlmToolParameter("old_string", "The text to replace, exactly as read showed it."),
                    new LlmToolParameter("new_string", "What replaces it."),
                    new LlmToolParameter("replace_all", "Replace every place old_string appears. Default false.", Required: false, Type: "boolean"),
                ])
            {
                Title = "Edit {path}",
                Kind = ToolKinds.Write,
            });
        }

        tools.Add(new LlmToolDefinition(new Tool(Grep),
            $"grep -rniE over the files under {Join(mounts)}: \"path:N:line\" for a match, \"path-N-line\" for a context line, \"--\" between groups.",
            [
                new LlmToolParameter("pattern", "A regular expression, as grep -E takes it; never a glob: `.*` matches any characters, and `*` repeats what stands before it."),
                new LlmToolParameter("path", $"A file or folder, searched through every subfolder. Default /: every mount but {ResultsPath}.", Required: false),
                new LlmToolParameter("include", "--include: only files whose name matches this glob, such as *.log.", Required: false),
                new LlmToolParameter("ignore_case", "-i, on unless false: false matches case exactly.", Required: false, Type: "boolean"),
                new LlmToolParameter("context", "-C: lines of context before and after each match.", Required: false, Type: "integer"),
                new LlmToolParameter("before_context", "-B: lines of context before each match.", Required: false, Type: "integer"),
                new LlmToolParameter("after_context", "-A: lines of context after each match.", Required: false, Type: "integer"),
                new LlmToolParameter("count", "-c: how many lines match in each file, instead of the lines.", Required: false, Type: "boolean"),
                new LlmToolParameter("files_with_matches", "-l: the names of the files that match, instead of the lines.", Required: false, Type: "boolean"),
            ])
        {
            ResultLimit = FileShape.ResultChars,
            Title = "grep \"{pattern}\"[ in {path}]",
            Kind = ToolKinds.Search,
        });

        tools.Add(new LlmToolDefinition(new Tool(Glob),
            $"Find files by a glob pattern over their paths. The files are under {Join(mounts)}.\n"
            + "- pattern: * matches within one folder or file name, ** across folders, ? one character, {a,b} either. A pattern without \"/\" matches the file's name in any folder: \"*.txt\" finds every .txt file.\n"
            + $"- path is the folder searched, which a pattern with \"/\" starts from. Default /: every mount but {ResultsPath}, from any folder.\n"
            + "- One path per line, newest first. To find text inside files, use grep.",
            [
                new LlmToolParameter("pattern", "The glob, such as \"**/*.md\" or \"*.log\"."),
                new LlmToolParameter("path", "The folder to search. Default /.", Required: false),
            ])
        {
            ResultLimit = FileShape.GlobResultChars,
            Title = "Find {pattern}[ in {path}]",
            Kind = ToolKinds.Search,
        });

        return tools;
    }

    /// <summary>Answers a call of a file tool over <paramref name="mounts"/>. A failure is a result the model reads and corrects.</summary>
    /// <param name="call">The call.</param>
    /// <param name="mounts">The mounts the tools reach.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <param name="elsewhere">
    /// What is said of a path outside every mount, from the tool and the path, where another tool reaches it; null where none does.
    /// </param>
    /// <param name="directory">The folder a relative path that names no mount starts in; null where there is none.</param>
    public static async Task<ToolOutput> ExecuteAsync(
        LlmToolCall call, IReadOnlyList<IFileMount> mounts, CancellationToken cancellationToken, Func<string, string, string>? elsewhere = null,
        string? directory = null)
    {
        var space = new Space(mounts, elsewhere is null ? null : path => elsewhere(call.Name.Name, path), directory);
        try
        {
            return call.Name.Name switch
            {
                Read => await ReadAsync(call, space, cancellationToken),
                Grep => await GrepAsync(call, space, cancellationToken),
                Glob => await GlobAsync(call, space, cancellationToken),
                Write or Edit => await ChangeAsync(call, space, cancellationToken),
                _ => Failed($"{call.Name.Name} is not a file tool."),
            };
        }
        catch (Refusal refusal)
        {
            return Failed(refusal.Message);
        }
    }

    // ---- read ---------------------------------------------------------------------------------

    private static async Task<ToolOutput> ReadAsync(LlmToolCall call, Space space, CancellationToken cancellationToken)
    {
        var limit = call.GetInt("limit");
        if (limit is < 1 or > FileShape.MaxLines)
            throw new Refusal($"limit is 1 to {FileShape.MaxLines} lines.");
        var path = Required(call, "path", "read needs a path: a file or a folder. read / lists the mounts.");
        var at = space.Resolve(path);

        switch (at)
        {
            case Root:
                return new ToolOutput(space.RootListing(), Outcome: FileShape.Number(space.Mounts.Count, "mount"));
            case Above above:
                var items = above.Below.Select(m => new FolderItem(m.Path[(above.Path.Length + 1)..].Split('/')[0], true)).DistinctBy(i => i.Name).ToList();
                return new ToolOutput(FileShape.Listing(above.Path, items), Outcome: Entries(items.Count));
            case InMount(var mount, var inside):
                var offset = call.GetInt("offset") is { } o and not 0 ? o : 1;
                var read = await mount.ReadAsync(inside, offset, limit ?? FileShape.MaxLines, cancellationToken);
                if (read.IsFailure)
                    return Failed(read.Error!);
                var view = read.Value!;
                var shown = Shown(mount, inside);
                if (view.Folder)
                    return new ToolOutput(FileShape.Listing(shown, view.Entries) + FileShape.Notes(view.Notes), Outcome: Entries(view.Entries.Count));
                if (view.Unread is { } unread)
                    return new ToolOutput($"{shown} is {unread}." + FileShape.Notes(view.Notes), Outcome: "not read");
                if (view.Picture is { } picture)
                    return new ToolOutput(
                        FileShape.Picture(shown, picture) + FileShape.Notes(view.Notes), Outcome: PictureOutcome,
                        Images: [picture with { Name = shown, HiddenAs = $"[You looked at {shown} here. It is no longer shown to you; {Read} it again to see it.]" }]);
                return new ToolOutput(
                    FileShape.Page(shown, view, offset, fromEnd: offset < 0) + FileShape.Notes(view.Notes),
                    Outcome: view.TotalLines == 0 ? "empty"
                        : view.Document ? DocumentOutcome + FileShape.Number(FileShape.PagesShown(view, fromEnd: offset < 0), "page")
                        : FileShape.Number(view.TotalLines, "line"));
            default:
                return Failed(space.Outside(path));
        }
    }

    // ---- glob ---------------------------------------------------------------------------------

    private static async Task<ToolOutput> GlobAsync(LlmToolCall call, Space space, CancellationToken cancellationToken)
    {
        var (pattern, path) = SplitPattern(call.GetString("pattern"), call.GetString("path"));
        if (pattern.Length == 0)
            throw new Refusal("glob needs a pattern, such as \"**/*.md\".");

        var targets = Targets(space, path, pattern, out var where);
        var paths = new List<FoundPath>();
        var notes = new List<string>();
        var failures = new List<string>();
        var truncated = false;
        foreach (var (mount, inside, relative) in targets)
        {
            var left = FileShape.MaxPaths - paths.Count;
            if (left <= 0)
            {
                notes.Add(StoppedBefore(targets, mount));
                break;
            }

            var found = await mount.GlobAsync(relative, inside, left, cancellationToken);
            if (found.IsFailure)
            {
                failures.Add(targets.Count == 1 ? found.Error! : $"{Shown(mount, inside)}: {found.Error}");
                continue;
            }

            paths.AddRange(found.Value!.Paths.Select(p => p with { Path = Shown(mount, p.Path) }));
            truncated |= found.Value.Truncated;
            notes.AddRange(found.Value.Notes ?? []);
        }

        if (targets.Count > 0 && failures.Count == targets.Count)
            return Failed(targets.Count == 1 ? failures[0] : $"glob in {where} failed: {failures[0]}");
        if (failures.Count > 0)
            notes.Add($"Not searched: {string.Join("; ", failures)}");

        // A pattern with folders in it stands for paths from the folder searched, which an empty answer says how to widen.
        if (paths.Count == 0 && pattern.Contains('/') && !pattern.StartsWith("**", StringComparison.Ordinal) && targets.Count == 1 && targets[0].Pattern == pattern)
            notes.Add($"The pattern was matched from that folder; \"**/{pattern}\" matches in any folder under it.");

        var searched = targets.Count > 0 ? Join([.. targets.Select(t => Shown(t.Mount, t.Inside))]) : where;
        var (text, outcome) = FileShape.Glob(searched, [.. paths.Take(FileShape.MaxPaths)], truncated || paths.Count > FileShape.MaxPaths, notes);
        return new ToolOutput(text, Outcome: outcome);
    }

    /// <summary>
    /// The pattern and the folder searched: an absolute pattern (<c>/conversation/attachments/*.txt</c>) carries its folder,
    /// the segments before its first wildcard.
    /// </summary>
    private static (string Pattern, string? Path) SplitPattern(string? pattern, string? path)
    {
        var text = (pattern ?? "").Trim().Replace('\\', '/');
        if (!text.StartsWith('/'))
            return (text, path);

        var segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var literal = segments.TakeWhile(s => s.IndexOfAny(['*', '?', '{', '[']) < 0).Count();
        if (literal == segments.Length)
            literal--;
        return (string.Join('/', segments.Skip(literal)), "/" + string.Join('/', segments.Take(literal)));
    }

    // ---- grep ---------------------------------------------------------------------------------

    private static async Task<ToolOutput> GrepAsync(LlmToolCall call, Space space, CancellationToken cancellationToken)
    {
        var pattern = call.GetString("pattern");
        if (string.IsNullOrEmpty(pattern))
            throw new Refusal("grep needs a pattern: the regular expression to find.");
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            throw new Refusal($"The pattern is a regular expression, as grep -E takes it, never a glob: {ex.Message}");
        }

        var context = Within(call, "context", 0, MaxContext);
        var query = new GrepQuery
        {
            Pattern = pattern,
            Include = string.IsNullOrWhiteSpace(call.GetString("include")) ? null : call.GetString("include")!.Trim(),
            IgnoreCase = call.GetBool("ignore_case") != false,
            Before = Within(call, "before_context", 0, MaxContext) ?? context ?? 0,
            After = Within(call, "after_context", 0, MaxContext) ?? context ?? 0,
            Count = call.GetBool("count") == true,
            FilesOnly = call.GetBool("files_with_matches") == true,
            Limit = FileShape.MaxMatches,
        };

        var targets = Targets(space, call.GetString("path"), null, out var where);
        var hits = new List<GrepHit>();
        var counts = new List<GrepTally>();
        var notes = new List<string>();
        var failures = new List<string>();
        bool truncated = false, incomplete = false;
        foreach (var (mount, inside, _) in targets)
        {
            var left = FileShape.MaxMatches - hits.Count(h => !h.Context);
            if (left <= 0)
            {
                notes.Add(StoppedBefore(targets, mount));
                break;
            }

            var found = await mount.GrepAsync(query with { Inside = inside, Limit = left }, cancellationToken);
            if (found.IsFailure)
            {
                failures.Add(targets.Count == 1 ? found.Error! : $"{Shown(mount, inside)}: {found.Error}");
                continue;
            }

            var value = found.Value!;
            hits.AddRange(value.Matches.Select(h => h with { Path = Shown(mount, h.Path) }));
            counts.AddRange((value.Counts ?? []).Select(c => c with { Path = Shown(mount, c.Path) }));
            truncated |= value.Truncated;
            incomplete |= value.Incomplete;
            notes.AddRange(value.Notes ?? []);
        }

        if (targets.Count > 0 && failures.Count == targets.Count)
            return Failed($"grep in {where} failed: {failures[0]}");
        if (failures.Count > 0)
            notes.Add($"Not searched: {string.Join("; ", failures)}");

        var (text, outcome) = FileShape.Grep(where, query, new GrepFound(hits, counts, truncated, incomplete), notes);
        return new ToolOutput(text, Outcome: outcome);
    }

    // The mounts a search that reached its most did not come to, so what they hold is not read as absent.
    private static string StoppedBefore(IReadOnlyList<(IFileMount Mount, string Inside, string Pattern)> targets, IFileMount next) =>
        $"Stopped at the most one search answers; not searched: {Join([.. targets.Select(t => t.Mount.Path).SkipWhile(p => p != next.Path)])}.";

    /// <summary>
    /// The mounts a search covers, each with the folder in it and the pattern relative to it: the one mount a path is in, or
    /// every mount under a folder above them. The conversation's results are searched only by a path that names them or
    /// <c>/conversation</c>: they quote what the other mounts hold, and the answers of earlier searches. A glob pattern with
    /// <c>/</c> that starts with a mount's own path reaches into that mount; any other is matched from every folder, since
    /// none starts at a mount.
    /// </summary>
    private static List<(IFileMount Mount, string Inside, string Pattern)> Targets(Space space, string? path, string? pattern, out string where)
    {
        var at = space.Resolve(string.IsNullOrWhiteSpace(path) ? "/" : path);
        switch (at)
        {
            case InMount(var mount, var inside):
                where = Shown(mount, inside);
                return [(mount, inside, pattern ?? "")];
            case Root or Above:
                var folder = at is Above above ? above.Path : "";
                where = folder.Length == 0 ? "/" : folder;
                var targets = new List<(IFileMount, string, string)>();
                IReadOnlyList<IFileMount> below = at is Above a ? a.Below
                    : space.Mounts.Where(m => m.Path != ResultsPath).ToList() is { Count: > 0 } others ? others : space.Mounts;
                var folders = pattern is not null && pattern.Contains('/') && !pattern.StartsWith("**", StringComparison.Ordinal);
                if (folders)
                    foreach (var mount in at is Above over ? over.Below : space.Mounts)
                        if (mount.Path[(folder.Length + 1)..] is var relative && pattern!.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase))
                            targets.Add((mount, "", pattern[(relative.Length + 1)..]));
                if (targets.Count == 0)
                    targets.AddRange(below.Select(mount => (mount, "", folders ? $"**/{pattern}" : pattern ?? "")));
                return targets;
            default:
                throw new Refusal(space.Outside(path!));
        }
    }

    // ---- write and edit -----------------------------------------------------------------------

    private static async Task<ToolOutput> ChangeAsync(LlmToolCall call, Space space, CancellationToken cancellationToken)
    {
        var tool = call.Name.Name;
        var path = Required(call, "path", $"{tool} needs a path: the file to change.");
        if (space.Resolve(path) is not InMount(var mount, var inside) || inside.Length == 0)
            throw new Refusal(space.Resolve(path) is Outside ? space.Outside(path) : $"{tool} changes a file: give its path, not a folder.");

        var shown = Shown(mount, inside);
        if (!mount.Writable)
            throw new Refusal($"{shown} is read-only: {mount.Path} holds {mount.About}."
                + (space.Writable.Count > 0 ? $" {tool} changes files under {Join(space.Writable.Select(m => m.Path).ToList())}." : ""));

        var read = await mount.ContentAsync(inside, cancellationToken);
        if (read.IsFailure)
            return Failed(read.Error!);
        var current = read.Value!;
        var before = current.Exists ? current.Text : "";

        string after, summary, done, outcome;
        if (tool == Write)
        {
            after = call.GetString("content") ?? "";
            if (current.Exists && string.Equals(before, after, StringComparison.Ordinal))
                throw new Refusal($"{shown} already holds that content, so the write changes nothing.");

            var lines = FileShape.Lines(after);
            summary = current.Exists
                ? $"Replace the whole of {shown}: {FileShape.Number(FileShape.Lines(before), "line")} before, {FileShape.Number(lines, "line")} after."
                : $"Make {shown}, {FileShape.Number(lines, "line")}.";
            done = $"Wrote {shown} ({FileShape.Number(lines, "line")}).";
            outcome = FileShape.Number(lines, "line");
        }
        else
        {
            if (!current.Exists)
                throw new Refusal($"{shown} does not exist, so it has none of that text; write makes a file.");

            var oldText = call.GetString("old_string") ?? "";
            var newText = call.GetString("new_string") ?? "";
            var edit = FileEdit.Apply(before, oldText, newText, call.GetBool("replace_all") == true);
            if (edit.Outcome != FileEditOutcome.Applied)
                throw new Refusal(EditRefusal(shown, before, edit));

            after = edit.Content!;
            var replacements = FileShape.Number(edit.Matches, "replacement");
            summary = $"In {shown}, replace \"{FileShape.Inline(oldText)}\" with \"{FileShape.Inline(newText)}\""
                + (edit.Matches > 1 ? $" ({replacements})." : ".");
            done = $"Edited {shown} ({replacements}).";
            outcome = replacements;
        }

        var diff = Region(shown, before, after);
        var title = $"{(tool == Write ? "Write" : "Edit")} {shown}";
        var written = await mount.WriteAsync(new FileWrite
        {
            Tool = tool,
            Inside = inside,
            Content = after,
            Before = before,
            Version = current.Version,
            Ask = new FileAsk(tool, shown, title, summary, diff),
        }, cancellationToken);
        if (written.IsFailure)
            return Failed(written.Error!);
        if (written.Value!.Conflict)
            return Failed($"{shown} changed since it was read, so nothing was written. Read it again and redo the {tool}.");

        var pending = written.Value.Undo is { } undo
            ? new PendingConfirmation(
                "chg_" + Guid.NewGuid().ToString("N"), tool, shown, shown, done, DateTimeOffset.MaxValue,
                Kind: "change", Edits: [diff], Payload: undo)
            : null;
        return new ToolOutput(
            done + FileShape.Notes((current.Notes ?? []).Concat(written.Value.Notes ?? [])),
            Pending: pending, Outcome: outcome);
    }

    private static string EditRefusal(string shown, string text, FileEditResult edit) => edit.Outcome switch
    {
        FileEditOutcome.NoAnchor => "old_string is empty. Give the text to replace; write replaces a whole file.",
        FileEditOutcome.NoMatch when string.IsNullOrWhiteSpace(text) => $"{shown} is empty, so it has none of that text; write fills it.",
        FileEditOutcome.NoMatch => $"old_string is not in {shown}. Read the file and copy the text exactly, without the line numbers.",
        FileEditOutcome.Ambiguous =>
            $"old_string appears {edit.Matches} times in {shown}, so which one was meant is unknown. "
            + "Include a surrounding line to make it unique, or set replace_all to replace every one.",
        _ => "new_string is the same as old_string, so the edit changes nothing.",
    };

    /// <summary>
    /// The change as a surface's diff: the whole file before and after, or, for a file longer than a diff holds, the lines
    /// from the first that differs to the last, with three lines either side.
    /// </summary>
    private static ChangeEdit Region(string path, string before, string after)
    {
        if (before.Length <= MaxDiffChars && after.Length <= MaxDiffChars)
            return new ChangeEdit(path, before, after);

        var a = before.Split('\n');
        var b = after.Split('\n');
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head])
            head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)])
            tail++;

        var from = Math.Max(0, head - 3);
        string Cut(string[] lines)
        {
            var to = Math.Min(lines.Length, lines.Length - tail + 3);
            var region = string.Join('\n', lines[from..to]);
            return region.Length <= MaxDiffChars ? region : region[..MaxDiffChars];
        }

        return new ChangeEdit(path, Cut(a), Cut(b), from + 1);
    }

    // ---- the file space -----------------------------------------------------------------------

    private static string Shown(IFileMount mount, string inside) => mount.Shown(inside);

    private static string Entries(int count) => count switch
    {
        0 => "empty",
        1 => "1 entry",
        _ => $"{count} entries",
    };

    private static string Join(IReadOnlyList<string> paths) =>
        paths.Count switch
        {
            0 => "no mount",
            1 => paths[0],
            _ => string.Join(", ", paths.Take(paths.Count - 1)) + " and " + paths[^1],
        };

    private static ToolOutput Failed(string text) => new(text, IsError: true);

    private static string Required(LlmToolCall call, string name, string refusal) =>
        call.GetString(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : throw new Refusal(refusal);

    private static int? Within(LlmToolCall call, string name, int least, int most) =>
        call.GetInt(name) is not { } value ? null
        : value < least || value > most ? throw new Refusal(most == int.MaxValue ? $"{name} is {least} or more." : $"{name} is {least} to {most}.")
        : value;

    /// <summary>The mounts of a call, and where a path stands among them.</summary>
    private sealed class Space(IReadOnlyList<IFileMount> mounts, Func<string, string>? elsewhere, string? directory)
    {
        public IReadOnlyList<IFileMount> Mounts { get; } = [.. mounts.OrderBy(m => m.Path, StringComparer.Ordinal)];

        public IReadOnlyList<IFileMount> Writable => [.. Mounts.Where(m => m.Writable)];

        /// <summary>
        /// Where a path stands. A relative one that starts with a mount's own path is that mount's, slash or not; any other is
        /// taken from the folder a command would take it from.
        /// </summary>
        public Place Resolve(string raw)
        {
            raw = raw.Trim();
            if (directory is null || raw.StartsWith('/'))
                return At(raw);
            var named = At(raw);
            return named is InMount or Above ? named : At($"{directory}/{raw}") is (InMount or Above) and var there ? there : named;
        }

        private Place At(string raw)
        {
            if (Normalize(raw) is not { } path)
                return new Outside();
            if (path == "/")
                return new Root();

            var mount = Mounts.Where(m => path == m.Path || path.StartsWith(m.Path + "/", StringComparison.Ordinal))
                .OrderByDescending(m => m.Path.Length).FirstOrDefault()
                ?? Mounts.Where(m => path.Equals(m.Path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(m.Path + "/", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => m.Path.Length).FirstOrDefault();
            if (mount is not null)
                return new InMount(mount, path.Length == mount.Path.Length ? "" : path[(mount.Path.Length + 1)..]);

            foreach (var known in Mounts)
            {
                if (known.InsideOf(path) is { } inside)
                    return new InMount(known, inside);
            }

            var below = Mounts.Where(m => m.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            return below.Count > 0 ? new Above(path, below) : new Outside();
        }

        public string RootListing() =>
            "/\n" + string.Join('\n', Mounts.Select(m => $"{m.Path}/  {m.About}{(m.Writable ? "" : " (read-only)")}"));

        public string Outside(string path) =>
            elsewhere is not null && !string.IsNullOrWhiteSpace(path)
                ? elsewhere(path.Trim())
                : $"{(string.IsNullOrWhiteSpace(path) ? "That path" : path.Trim())} is outside every mount. "
                  + $"The files are under {Join(Mounts.Select(m => m.Path).ToList())}; read / lists them.";

        /// <summary><paramref name="raw"/> as an absolute path with <c>.</c> and <c>..</c> resolved; null when it climbs above <c>/</c>.</summary>
        private static string? Normalize(string raw)
        {
            var segments = new List<string>();
            foreach (var segment in raw.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".")
                    continue;
                if (segment == "..")
                {
                    if (segments.Count == 0)
                        return null;
                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            return "/" + string.Join('/', segments);
        }
    }

    private abstract record Place;

    private sealed record Root : Place;

    private sealed record Above(string Path, IReadOnlyList<IFileMount> Below) : Place;

    private sealed record InMount(IFileMount Mount, string Inside) : Place;

    private sealed record Outside : Place;

    private sealed class Refusal(string message) : Exception(message);
}
