using System.Globalization;
using System.Text;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>recall</c>: the model's way into everything saved about the person, the lines the block shows and every entry it
/// does not (what the person shared, an expired entry, a line past the block's share). Words search the memory; an
/// entry's key reads that entry whole, a window's share at a time.
/// </summary>
/// <remarks>
/// It is offered on every turn whatever the memory holds: what a small model knows of the person is what makes it a
/// personal assistant, so the tool that reaches that knowledge is never missing.
/// </remarks>
internal sealed class RecallTool(
    string subject, string plugin, IMemoryStore memories, ILlmContextWindow window, HarnessOptions options,
    TimeZoneInfo zone, TimeProvider clock, ILlmImageInput images)
{
    /// <summary>The characters per token the budget assumes, as the memory block's does.</summary>
    private const double CharsPerToken = 3.5;

    /// <summary>The window assumed before the server has told the harness one.</summary>
    private const int FallbackWindow = 4096;

    /// <summary>The most matches a search lists, whatever the window.</summary>
    private const int MaxMatches = 8;

    /// <summary>The text every result that shows the entry <paramref name="key"/> holds, and no result that does not.</summary>
    public static string KeyMark(string key) => $"key {key}: ";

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

    public async Task<ToolOutput> RecallAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var query = (call.Arg("query") ?? string.Empty).Trim();
        if (query.Length == 0)
            return $"Error: {BaseTools.Recall} needs query: words the saved entry would hold, or its key.";

        var budget = await BudgetAsync(cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        if (await memories.GetAsync(subject, plugin, query, cancellationToken) is { } entry)
            return await WithPicturesAsync(entry, Read(entry, Math.Max(1, call.GetInt("offset") ?? 1), budget, today), cancellationToken);

        var found = await memories.SearchAsync(subject, plugin, query, MaxMatches, cancellationToken);
        if (found.Count == 0)
            return $"Nothing saved holds \"{query}\". Answer from <person>, <memory> or another tool when one holds it.";

        // What holds now before what has expired, each in the search's own order.
        var ordered = found.Where(m => !m.Memory.ExpiredOn(today)).Concat(found.Where(m => m.Memory.ExpiredOn(today))).ToList();
        var text = new StringBuilder();
        var listed = 0;
        foreach (var match in ordered)
        {
            // An excerpt that is the summary again says nothing the heading does not.
            var excerpt = Flat(match.Excerpt);
            var line = $"- {KeyMark(match.Memory.Key)}{Heading(match.Memory, today)}\n"
                + (excerpt == Flat(match.Memory.Summary) ? "" : $"  {excerpt}\n");
            if (listed > 0 && text.Length + line.Length > budget)
                break;
            text.Append(line);
            listed++;
        }

        return $"{listed} saved {(listed == 1 ? "entry matches" : "entries match")}; give a key to read one whole:\n{text}{Precedence}";
    }

    // A saved entry is the person's word from some earlier day; what they set in <person> is what holds, and the result
    // says so where the model weighs the two, nearer the reply than the block's header.
    private const string Precedence = "Where an entry disagrees with <person>, <person> is right.";

    // An entry's pictures, shown to the model for the rest of the turn when it reads pictures, as view_image shows one.
    private async Task<ToolOutput> WithPicturesAsync(MemoryRecord entry, string text, CancellationToken cancellationToken)
    {
        var pictures = (entry.Files ?? []).Where(f => f.Kind == TurnAttachment.Image).ToList();
        if (pictures.Count == 0)
            return text;
        if (!(await images.GetAsync(cancellationToken)).Accepted)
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

    // The entry's line, the day it was saved, and its last day or that it has passed.
    private string Heading(MemoryRecord entry, DateOnly today)
    {
        var heading = $"{entry.Summary} (saved {PersonKnowledge.Day(entry.WrittenAt, zone)}";
        if (entry.Until is { } until)
            heading += entry.ExpiredOn(today)
                ? $"; EXPIRED {until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
                : $"; holds until {until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        return heading + ")";
    }

    private static string Flat(string excerpt) =>
        string.Join(' ', excerpt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async Task<int> BudgetAsync(CancellationToken cancellationToken)
    {
        var known = await window.GetAsync(cancellationToken);
        return (int)((known > 0 ? known : FallbackWindow) * options.RecallShare * CharsPerToken);
    }
}
