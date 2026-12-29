using System.Globalization;
using System.Text;

using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>recall</c>: the model's way into everything saved about the person, the lines the block shows and every entry it
/// does not (what the person shared, an expired entry, a line past the block's share). Words search the memory, by the
/// words entries hold and, where the host embeds, by meaning (<see cref="MemorySearch"/>); an entry's key reads that entry
/// whole, a window's share at a time.
/// </summary>
/// <remarks>
/// <para>
/// It is offered on every turn whatever the memory holds: what a small model knows of the person is what makes it a
/// personal assistant, so the tool that reaches that knowledge is never missing.
/// </para>
/// <para>
/// A private entry is found by its summary alone and listed as private. Read by its key, it is opened only by the host
/// that sealed it (<paramref name="open"/>, a <c>memory.open</c> the host answers): opened, its text and pictures are
/// shown for the turn and kept for its later pages, never written back; left closed, the result says so and why. With no
/// <paramref name="open"/>, as on a harness whose host seals nothing, a private entry stays closed.
/// </para>
/// <para>
/// For an agent without the person's <paramref name="memory"/>, it searches the agent's knowledge alone, under a definition
/// of its own (<see cref="KnowledgeDefinition"/>) that speaks of the agent's reference notes and of nothing saved about the
/// person.
/// </para>
/// </remarks>
internal sealed class RecallTool(
    string subject, string plugin, IMemoryStore memories, MemorySearch search, EmbeddingEngine engine, AgentKnowledge knowledge, ILlmContextWindow window, HarnessOptions options,
    TimeZoneInfo zone, TimeProvider clock, PictureReading images,
    Func<string, MemoryRecord, CancellationToken, Task<MemoryOpening?>>? open = null, bool memory = true)
{
    // The private entries the turn opened, by key, and the ones the person left closed: a later page of an opened entry
    // reads what was opened, and an entry the person declined is not put to them again in the same turn.
    private readonly Dictionary<string, (MemoryRecord Entry, IReadOnlyList<MemoryFileBytes> Pictures)> _opened = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declined = new(StringComparer.Ordinal);

    /// <summary>The characters per token the budget assumes, as the memory block's does.</summary>
    private const double CharsPerToken = 3.5;

    /// <summary>The window assumed before the server has told the harness one.</summary>
    private const int FallbackWindow = 4096;

    /// <summary>The most pictures of one entry a result shows.</summary>
    private const int MaxPictures = 3;

    /// <summary>The most matches a search lists, whatever the window.</summary>
    private const int MaxMatches = 8;

    /// <summary>The text every result that shows the entry <paramref name="key"/> holds, and no result that does not.</summary>
    public static string KeyMark(string key) => $"key {key}: ";

    /// <summary>Whether <paramref name="result"/>, a result of <c>recall</c>, names the entry <paramref name="key"/> at all.</summary>
    public static bool Names(string result, string key) =>
        result.StartsWith(KeyMark(key), StringComparison.Ordinal) || LineOf(result, key).Length > 0 || Beside(result, key);

    /// <summary>
    /// Whether <paramref name="result"/>, a result of <c>recall</c>, showed the text of the entry <paramref name="key"/>: read whole, listed
    /// with its line, or named beside a page. Of a private entry that stayed closed it showed the title alone.
    /// </summary>
    public static bool Shows(string result, string key) =>
        result.StartsWith(KeyMark(key), StringComparison.Ordinal)
        || LineOf(result, key) is { Length: > 0 } line && !line.Contains(ClosedMark, StringComparison.Ordinal)
        || Beside(result, key);

    /// <summary>The line that lists the entry <paramref name="key"/> in <paramref name="text"/>; empty when none does.</summary>
    internal static string LineOf(string text, string key)
    {
        var mark = "- " + KeyMark(key);
        for (var at = text.IndexOf(mark, StringComparison.Ordinal); at >= 0; at = text.IndexOf(mark, at + 1, StringComparison.Ordinal))
            if (at == 0 || text[at - 1] == '\n')
                return text.IndexOf('\n', at) is >= 0 and var end ? text[at..end] : text[at..];
        return "";
    }

    private static bool Beside(string result, string key) =>
        result.LastIndexOf("\n" + OthersLead, StringComparison.Ordinal) is >= 0 and var at && result.IndexOf($"(key {key})", at, StringComparison.Ordinal) >= 0;

    // The words that name the entries found beside a page that is read whole.
    private const string OthersLead = "Other entries that match: ";

    /// <summary>The words of a closed private entry's heading.</summary>
    internal const string ClosedMark = "(private, opening it asks the person; ";

    /// <summary>Whether <paramref name="result"/>, a result of <c>recall</c>, read an entry whole: it opens with the entry's key.</summary>
    public static bool ReadWhole(string result) => result.StartsWith("key ", StringComparison.Ordinal);

    /// <summary>The definition of <c>recall</c>.</summary>
    public static LlmToolDefinition Definition { get; } = new(
        new Tool(BaseTools.Recall),
        "Searches everything saved about the person, the saved lines and what they shared, or reads one entry whole.\n"
        + "- Use when the request may need something saved that <memory> does not show; not for what <person> or <memory> holds.\n"
        + "- Give words the entry would hold; give an entry's key to read all of it.",
        [
            new LlmToolParameter("query", "Words the entry would hold, or an entry's key."),
            new LlmToolParameter("offset", "For a long entry: the line to read from.", Required: false, Type: "integer"),
        ])
    {
        // The tool sizes its own result by the window; this only keeps the harness's default cut from applying.
        ResultLimit = 64_000,
        Title = "Recall \"{query}\"",
        Kind = ToolClasses.Read,
    };

    /// <summary>The definition of <c>recall</c> where the person gave folders of their own (<see cref="HarnessOptions.PersonFiles"/>).</summary>
    public static LlmToolDefinition FilesDefinition { get; } = new(
        new Tool(BaseTools.Recall),
        "Searches everything saved about the person and the files of their folders, by words and by meaning, or reads one entry whole.\n"
        + "- Use when the request may need something saved, or a file, that <memory> does not show; not for what <person> or <memory> holds.\n"
        + "- Give words the entry or the file would hold; give an entry's key to read all of it.",
        [
            new LlmToolParameter("query", "Words the entry or the file would hold, or an entry's key."),
            new LlmToolParameter("offset", "For a long entry: the line to read from.", Required: false, Type: "integer"),
        ])
    {
        ResultLimit = 64_000,
        Title = "Recall \"{query}\"",
        Kind = ToolClasses.Read,
    };

    /// <summary>The definition of <c>recall</c> for an agent without the person's memory: its reference notes alone.</summary>
    public static LlmToolDefinition KnowledgeDefinition { get; } = new(
        new Tool(BaseTools.Recall),
        "Searches this assistant's reference notes by their words and meaning.\n"
        + "- Give words a note would hold; open a document it lists whole with the read tool.",
        [new LlmToolParameter("query", "Words the note would hold.")])
    {
        ResultLimit = 64_000,
        Title = "Recall \"{query}\"",
        Kind = ToolClasses.Read,
    };

    public async Task<ToolOutput> RecallAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var query = (call.Arg("query") ?? string.Empty).Trim();
        if (query.Length == 0)
            return memory
                ? $"Error: {BaseTools.Recall} needs query: words the saved entry would hold, or its key."
                : $"Error: {BaseTools.Recall} needs query: words a reference note would hold.";
        if (!memory)
            return await NotesAsync(query, cancellationToken);

        var budget = await BudgetAsync(cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var offset = Math.Max(1, call.GetInt("offset") ?? 1);
        // The pictures of a page are asked for apart from what they say.
        var pictures = query.EndsWith(PicturesOf, StringComparison.OrdinalIgnoreCase);
        if (pictures && await memories.GetAsync(subject, plugin, query[..^PicturesOf.Length].Trim(), cancellationToken) is { Page: true, Private: false } shown)
            return await WithPicturesAsync(shown, $"{KeyMark(shown.Key)}{Heading(shown, today)}", cancellationToken);
        if (await memories.GetAsync(subject, plugin, query, cancellationToken) is { } entry)
            return entry.Private
                ? await ReadPrivateAsync(call.Id ?? Guid.NewGuid().ToString("N"), entry, offset, budget, today, cancellationToken)
                : entry.Page && entry.UnreadPictures.Count == 0
                    ? Read(entry, offset, budget, today) + PictureHint(entry)
                    : await WithPicturesAsync(entry, Read(entry, offset, budget, today), cancellationToken);
        // The entries holding the query's words and those nearest it by meaning, which finds an entry in other words or
        // another language than the query's.
        var (found, byMeaning) = await search.SearchAsync(new MemoryFind(subject, plugin, query, MemorySearchCallers.Recall, MaxMatches), cancellationToken);
        if (knowledge.PersonFiles)
            return await WithFilesAsync(query, found, byMeaning, budget, today, cancellationToken);
        // The agent's own knowledge comes after the person's: its passages, by their words and by meaning.
        var (notes, _) = await FindNotesAsync(query, cancellationToken);
        if (found.Count == 0 && notes.Count == 0)
            return byMeaning
                ? $"Nothing saved holds \"{query}\". Answer from <person>, <memory> or another tool when one holds it."
                : $"No saved entry holds the words \"{query}\". {WordsAlone}";

        // One page is what the words mean: read whole, since a model that is shown its excerpt answers from the excerpt.
        var meant = found.Count == 1 ? found[0] : found.Where(m => PaperMarks.SameThing(m.Memory.Summary, query)).ToList() is [var one] ? one : null;
        if (meant is { Memory: { Page: true, Private: false } } && notes.Count == 0)
        {
            var others = found.Where(m => m != meant).Select(m => $"{m.Memory.Summary} (key {m.Memory.Key})").ToList();
            var whole = Read(meant.Memory, 1, budget, today) + PictureHint(meant.Memory);
            return others.Count == 0 ? whole : $"{whole}\n{OthersLead}{string.Join("; ", others)}.";
        }

        var listing = Listing(found, budget, today);
        if (notes.Count == 0)
            return listing;

        return $"{listing}{(listing.Length == 0 ? "" : "\n")}{Notes(notes, budget - listing.Length)}";
    }

    // The saved entries that match, a line each with what of them fits; empty when none does.
    private string Listing(IReadOnlyList<MemoryMatch> found, int budget, DateOnly today)
    {
        // What holds now before what has expired, each in the search's own order.
        var ordered = found.Where(m => !m.Memory.ExpiredOn(today)).Concat(found.Where(m => m.Memory.ExpiredOn(today))).ToList();
        var text = new StringBuilder();
        var listed = 0;
        foreach (var match in ordered)
        {
            var line = $"- {KeyMark(match.Memory.Key)}{Heading(match.Memory, today)}\n"
                + (Excerpt(match) is { } excerpt ? $"  {excerpt}\n" : "");
            if (listed > 0 && text.Length + line.Length > budget)
                break;
            text.Append(line);
            listed++;
        }

        return listed == 0
            ? ""
            : $"{Matching(listed, found.Count)}; to see all of one, call the 'recall' tool again with its key as the query:\n{text}{Precedence}";
    }

    // The most files a result names, and how many of them say what fits whole; the rest say the beginning of it.
    private const int MostFiles = 6, FilesWhole = 2, FileExcerpt = 240;

    private const string FilesLead = "Files of the person's that may fit, the likeliest first. Judge by what stands in them; none has to be the one";

    // What is saved, then the person's files. A file is always near something, so the files are a list to judge and never an answer.
    private async Task<ToolOutput> WithFilesAsync(
        string query, IReadOnlyList<MemoryMatch> found, bool byMeaning, int budget, DateOnly today, CancellationToken cancellationToken)
    {
        var listing = Listing(found, budget, today);
        await knowledge.FolderAsync(plugin, cancellationToken);
        var files = (await engine.SearchFilesAsync(new FileSearchRequest(plugin, query, MostFiles), cancellationToken)).Hits;
        if (files.Count == 0)
            return listing.Length > 0 ? listing
                : byMeaning ? $"Nothing saved holds \"{query}\", and no file of the person's folders."
                : $"Nothing saved holds the words \"{query}\", and no file of the person's folders. {WordsAlone}";

        var text = new StringBuilder(listing).Append(listing.Length == 0 ? "" : "\n").Append(FilesLead).Append(":\n");
        for (var i = 0; i < files.Count; i++)
        {
            var path = knowledge.DisplayPath(plugin, files[i].Collection, files[i].Path);
            text.Append("- ").Append(path).Append(Changed(files[i].Path)).Append('\n');
            if (files[i].Text?.Trim() is not { Length: > 0 } passage)
                continue;
            var shown = i < FilesWhole && text.Length + passage.Length < budget ? passage : Flat(passage);
            if (shown != passage && shown.Length > FileExcerpt)
                shown = shown[..FileExcerpt] + "…";
            text.Append(FileShape.Quoted(path, string.Join('\n', shown.Split('\n').Where(l => l.Trim().Length > 0).Select(l => l.TrimEnd())))).Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }

    // When a file was changed last: of two that fit the person often means the newer.
    private string Changed(string path)
    {
        try
        {
            return File.Exists(path) ? $" (changed {TimeZoneInfo.ConvertTime(File.GetLastWriteTimeUtc(path), TimeZoneInfo.Utc, zone):yyyy-MM-dd})" : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>What follows a page's key in the query that asks to see its pictures.</summary>
    private const string PicturesOf = " pictures";

    // A page's pictures are read into its text. Shown each time as well, they would take the window, and a turn with a picture in view
    // has no check of the figures in its answer.
    private static string PictureHint(MemoryRecord page) =>
        (page.Files ?? []).Any(f => f.Kind == TurnAttachment.Image)
            ? $"\nWhat its pictures say is above. To look at them yourself, call the '{BaseTools.Recall}' tool with \"{page.Key}{PicturesOf}\"."
            : "";

    // How many entries match, or that these are the best of more: the search answers its most, or the budget took fewer.
    private static string Matching(int listed, int found) =>
        listed < found || found >= MaxMatches ? $"The {listed} saved entries that match best; more may match"
        : listed == 1 ? "1 saved entry matches" : $"{listed} saved entries match";

    // The agent's reference notes that hold the query, by their words and by meaning, for an agent without memory.
    private async Task<ToolOutput> NotesAsync(string query, CancellationToken cancellationToken)
    {
        var (notes, byMeaning) = await FindNotesAsync(query, cancellationToken);
        if (notes.Count > 0)
            return Notes(notes, await BudgetAsync(cancellationToken));
        return byMeaning
            ? $"No reference note of this assistant holds \"{query}\". Answer from another tool when one holds it."
            : $"No reference note of this assistant holds the words \"{query}\". {WordsAlone}";
    }

    // What an empty result says when the search by meaning did not run: something saved in other words was then not looked for.
    private const string WordsAlone =
        "The search by meaning did not run, so it may be there in other words: search once more with other words, else say that you could not find it.";

    private async Task<SearchResult> FindNotesAsync(string query, CancellationToken cancellationToken)
    {
        await knowledge.FolderAsync(plugin, cancellationToken);
        return await engine.SearchAsync(new SearchRequest(query, SearchCallers.Model, [], MaxMatches, WithText: true) { Owner = plugin }, cancellationToken);
    }

    private const string NotesLead = "Reference notes of this assistant's knowledge";

    /// <summary>Whether <paramref name="result"/>, a result of <c>recall</c>, shows reference notes.</summary>
    public static bool ShowsNotes(string result) => result.Contains(NotesLead + " match", StringComparison.Ordinal) || result.Contains(FilesLead, StringComparison.Ordinal);

    // The notes that match, best first, each with its passage whole while the characters left to them last; one that does not fit has the
    // words around its match, and a shorter one after it may still stand whole.
    private string Notes(IReadOnlyList<SearchHit> notes, int left)
    {
        var text = new StringBuilder(NotesLead).Append(" match; open a document whole with the read tool:\n");
        foreach (var hit in notes)
        {
            text.Append("- ").Append(hit.Title).Append(" (").Append(knowledge.DisplayPath(plugin, hit.Collection, hit.Path)).Append(")\n");
            var whole = hit.Text?.Trim() ?? "";
            var shown = whole.Length > 0 && whole.Length <= left ? whole : Flat(hit.Excerpt);
            if (shown.Length == 0 || Flat(shown) == Flat(hit.Title))
                continue;
            left -= shown.Length;
            text.Append(FileShape.Quoted(
                knowledge.DisplayPath(plugin, hit.Collection, hit.Path),
                string.Join('\n', shown.Split('\n').Where(l => l.Trim().Length > 0).Select(l => l.TrimEnd())))).Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }

    // A private entry read by its key: opened by the host for this turn, or left closed with the reason.
    private async Task<ToolOutput> ReadPrivateAsync(
        string callId, MemoryRecord entry, int offset, int budget, DateOnly today, CancellationToken cancellationToken)
    {
        if (!_opened.TryGetValue(entry.Key, out var opened))
        {
            if (open is null)
                return $"{entry.Key} is a private entry, \"{entry.Summary}\": only the person's own device opens it, and it "
                    + "stays closed here. Tell the person it is private; answer from anything else you have.";
            if (_declined.Contains(entry.Key))
                return Closed(entry, MemoryOpenRefusals.Declined);

            var answer = await open(callId, entry, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (answer is null || answer.Refused is not null || answer.Body is null)
            {
                var reason = answer?.Refused ?? MemoryOpenRefusals.Away;
                if (reason == MemoryOpenRefusals.Declined)
                    _declined.Add(entry.Key);
                return Closed(entry, reason);
            }

            opened = (entry with { Body = answer.Body }, answer.Pictures ?? []);
            _opened[entry.Key] = opened;
        }

        var text = Read(opened.Entry, offset, budget, today);
        var pictures = (entry.Files ?? []).Where(f => f.Kind == TurnAttachment.Image).ToList();
        if (pictures.Count == 0)
            return text;
        if (!await images.ReadsAsync(cancellationToken))
            return pictures.Count == 1
                ? $"{text}\nIt holds a picture you cannot read."
                : $"{text}\nIt holds {pictures.Count} pictures you cannot read.";

        var shown = new List<LlmImage>();
        foreach (var picture in pictures)
        {
            if (opened.Pictures.FirstOrDefault(p => p.Id == picture.Id) is not { } bytes)
                continue;
            shown.Add(new LlmImage(picture.MimeType, () => bytes.Bytes, $"{picture.Name} of memory entry {entry.Key}", bytes.Bytes.LongLength)
            {
                HiddenAs = $"[You looked at {picture.Name} of private memory entry {entry.Key} here. It is no longer shown to you; "
                    + $"{BaseTools.Recall} its key to ask the person to open it again.]",
            });
        }

        return shown.Count == 0
            ? text
            : new ToolOutput(
                shown.Count == 1
                    ? $"{text}\nIts picture is attached below for this turn."
                    : $"{text}\nIts {shown.Count} pictures are attached below for this turn.",
                Images: shown);
    }

    // What the model reads of a private entry left closed: what it is, why it stays closed, and what to do instead.
    private static string Closed(MemoryRecord entry, string reason) =>
        reason == MemoryOpenRefusals.Declined
            ? $"{entry.Key} is a private entry, \"{entry.Summary}\", and stays closed: the person did not unlock it. "
                + "Tell them it stays closed unless they unlock it; answer from anything else you have."
            : $"{entry.Key} is a private entry, \"{entry.Summary}\", and stays closed: nobody is at the device to unlock it. "
                + "Say it opens only while the person is there to unlock it; answer from anything else you have.";

    /// <summary>Whether <paramref name="result"/>, a result of <c>recall</c>, showed a private entry the person opened.</summary>
    public static bool OpenedPrivate(string result)
    {
        if (!ReadWhole(result))
            return false;
        var end = result.IndexOf('\n', StringComparison.Ordinal);
        return (end < 0 ? result : result[..end]).Contains(OpenedMark, StringComparison.Ordinal);
    }

    // The words of an opened private entry's heading.
    private const string OpenedMark = "private, opened by the person for this turn";

    // A saved entry is the person's word from some earlier day; what they set in <person> is what holds, and the result
    // says so where the model weighs the two, nearer the reply than the block's header.
    private const string Precedence = "Where an entry disagrees with <person>, <person> is right.";

    // An entry's pictures, shown to the model for the rest of the turn when it reads pictures, as view_image shows one.
    private async Task<ToolOutput> WithPicturesAsync(MemoryRecord entry, string text, CancellationToken cancellationToken)
    {
        var pictures = (entry.Files ?? []).Where(f => f.Kind == TurnAttachment.Image).ToList();
        if (pictures.Count == 0)
            return text;
        // A page gathers papers over the years, and each picture takes its share of the window: the newest are shown.
        if (pictures.Count > MaxPictures)
        {
            text += $"\nNot shown, their words are above: {string.Join(", ", pictures.SkipLast(MaxPictures).Select(p => p.Name))}.";
            pictures = [.. pictures.TakeLast(MaxPictures)];
        }

        if (!await images.ReadsAsync(cancellationToken))
            return pictures.Count == 1
                ? $"{text}\nIt holds a picture you cannot read."
                : $"{text}\nIt holds {pictures.Count} pictures you cannot read.";

        var shown = new List<LlmImage>();
        foreach (var picture in pictures)
        {
            if (await memories.ReadFileAsync(subject, plugin, entry.Key, picture.Id, cancellationToken) is not { } bytes)
                continue;
            shown.Add(new LlmImage(picture.MimeType, () => bytes, $"{picture.Name} of memory entry {entry.Key}", picture.Size)
            {
                HiddenAs = $"[You looked at {picture.Name} of memory entry {entry.Key} here. It is no longer shown to you; "
                    + $"{BaseTools.Recall} its key to see it again.]",
            });
        }

        return shown.Count == 0
            ? text
            : new ToolOutput(
                shown.Count == 1
                    ? $"{text}\nIts picture is attached below for this turn."
                    : $"{text}\nIts {shown.Count} pictures are attached below for this turn.",
                Images: shown);
    }

    // An entry read from a line on, as many lines as the budget takes, and where to read on when it holds more.
    private string Read(MemoryRecord entry, int offset, int budget, DateOnly today)
    {
        var text = new StringBuilder();
        text.Append(KeyMark(entry.Key)).Append(Heading(entry, today)).Append('\n');
        if (entry.Body.Length == 0)
            return text.Append(Precedence).ToString();

        var lines = entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (offset > lines.Length)
            return text.Append($"The entry has {lines.Length} lines; offset {offset} is past its end.").ToString();

        var index = offset - 1;
        for (; index < lines.Length; index++)
        {
            var line = lines[index] + "\n";
            if (index > offset - 1 && text.Length + line.Length > budget)
                break;
            text.Append(line);
        }

        if (index < lines.Length)
            text.Append($"[{lines.Length - index} more lines: {BaseTools.Recall} with this key and offset {index + 1}]\n");
        return text.Append(Precedence).ToString();
    }

    private string Heading(MemoryRecord entry, DateOnly today) => Heading(entry, zone, today, _opened.ContainsKey(entry.Key));

    /// <summary>
    /// The entry's line, whether it is private (and opened this turn), the day it was saved in <paramref name="zone"/>, and
    /// its last day or that it has passed by <paramref name="today"/>.
    /// </summary>
    internal static string Heading(MemoryRecord entry, TimeZoneInfo zone, DateOnly today, bool opened = false)
    {
        var kind = !entry.Private ? "(" : opened ? $"({OpenedMark}; " : ClosedMark;
        var heading = $"{entry.Summary} {kind}saved {PersonKnowledge.Day(entry.WrittenAt, zone)}";
        if (entry.Until is { } until)
            heading += entry.ExpiredOn(today)
                ? $"; EXPIRED {until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
                : $"; holds until {until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        if (entry.Body.Contains("\n" + Doubt.Lead, StringComparison.Ordinal))
            heading += "; some of its numbers are UNSURE, read it whole before giving one";
        return heading + ")";
    }

    /// <summary>The longest excerpt shown beside a message, and the longest start of an entry shown for a match of its title, in characters.</summary>
    internal const int ExcerptChars = 240;

    /// <summary>
    /// What stands under a match's heading: the entry's text when it has at most <see cref="ExcerptChars"/> characters; else the words around
    /// the match, at most that many characters when <paramref name="cut"/>, or, where those words are the title's, the start of the text, and
    /// a line that says that the entry goes on. Null for a private entry, which is matched by its title alone and says that it is private.
    /// </summary>
    /// <remarks>
    /// A heading with nothing under it is read as an entry that holds nothing, so an entry with no text says so. A part of a text is read as
    /// all of it, and the model then says that the entry does not hold what stands elsewhere in it: the line sends it to the rest. The
    /// excerpt's own marks do not tell: a snippet from the start of a long entry's second passage opens with none. A shorter line ("a part of
    /// it: call 'recall' with its key for the rest") is followed less often: 222 of 240 such questions answered, 230 with this one.
    /// </remarks>
    internal static string? Excerpt(MemoryMatch match, bool cut = false)
    {
        if (match.Memory.Private)
            return null;
        var text = Flat(match.Memory.Body);
        var title = Flat(match.Memory.Summary);
        var shown = Flat(match.Excerpt);
        if (title.Contains(shown.Trim('…', ' '), StringComparison.Ordinal))
        {
            if (text.Length == 0 || text == title)
                return match.Memory.Files is { Count: > 0 } files
                    ? $"(no text; it holds {string.Join(", ", files.Select(f => f.Name))})"
                    : "(no text: the line above is all of it)";
            (shown, cut) = (text, true);
        }

        // A text that fits stands whole: the line would send the model for less than the line is long.
        if (text.Length is > 0 and <= ExcerptChars)
            shown = text;
        if (cut && shown.Length > ExcerptChars)
            shown = shown[..ExcerptChars] + "…";
        return shown.Contains(text, StringComparison.Ordinal)
            ? shown
            : $"{shown}\n  (cut here: the entry goes on. To read the rest, call the '{BaseTools.Recall}' tool with its key, {match.Memory.Key}.)";
    }

    internal static string Flat(string excerpt) =>
        string.Join(' ', excerpt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async Task<int> BudgetAsync(CancellationToken cancellationToken)
    {
        var known = await window.GetAsync(cancellationToken);
        return (int)((known > 0 ? known : FallbackWindow) * options.RecallShare * CharsPerToken);
    }
}
