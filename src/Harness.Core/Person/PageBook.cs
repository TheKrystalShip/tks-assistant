using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Holdings;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>Who keeps something on a page, where, and in whose zone its days are.</summary>
internal sealed record PageScope(string Plugin, string Subject, string ConversationId, TimeZoneInfo Zone, MemorySource? Source)
{
    /// <summary>The person's message the turn answers; null in a turn nobody started.</summary>
    public string? Asked { get; init; }
}

/// <summary>What the assistant asked to keep: the words, the file that goes with them, the page they join, and how long a cover lasts.</summary>
internal sealed record PageAddition(string? Title, string? Text, string? Attachment, string? AddTo, string? CoveredUntil);

/// <summary>A file of the conversation as its file space names it, and whether the message being answered brought it.</summary>
internal sealed record ConversationFile(string Name, StoredAttachment File, bool OfThisMessage);

/// <summary>What was kept: the page as it stands, whether it is new, the files added, and what the assistant is to know of it.</summary>
internal sealed record PageKept(MemoryRecord Page, bool New, IReadOnlyList<MemoryFile> Files, IReadOnlyList<string> Notes);

/// <summary>
/// The pages of a person's memory (<see cref="MemoryRecord.Page"/>): one for each thing they own or were sent, holding its papers.
/// The assistant adds to one with <c>keep</c>, and the reading of each picture is added after (<see cref="MemoryReading"/>). What stands
/// on a page is never rewritten by either, so a later paper cannot spoil an earlier one; the person corrects a page on the Memory
/// page like any entry.
/// </summary>
/// <remarks>
/// Three things are questioned once and done when asked for again, since only the person knows: a paper that came with a question and
/// no word of keeping it, a new page beside one that seems to be of the same thing, and a paper with the date and the amount of one
/// that is kept.
/// </remarks>
internal sealed partial class PageBook(
    IMemoryStore memories, NoticeBook notices, HoldingsStore holdings, IOptions<MemoryOptions> limits, TimeProvider clock,
    IHoldingRules? rules = null) : IDisposable
{
    /// <summary>The most characters one addition's words are: a paper's facts, not its transcription, which a reading adds.</summary>
    internal const int MaxTextLength = 4000;

    /// <summary>What names every file of the message.</summary>
    internal const string All = "all";

    /// <summary>The most pages a refusal lists.</summary>
    private const int Listed = 8;

    // A page is read, added to and written whole, by a turn and by a reading that took seconds.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, bool> _questioned = new(StringComparer.Ordinal);

    public void Dispose() => _gate.Dispose();

    /// <summary>Adds to a page, or starts one. A refusal says what to do instead, and then nothing was kept.</summary>
    public async Task<Answer<PageKept>> KeepAsync(
        PageScope scope, PageAddition asked, IReadOnlyList<ConversationFile> files, CancellationToken cancellationToken)
    {
        var text = asked.Text?.Trim() ?? "";
        if (text.Length == 0)
            return No("keep needs text: what the paper says or what they told you, in a few lines.");
        if (text.Length > MaxTextLength)
            return No($"the text is {text.Length} characters and the most is {MaxTextLength}. Keep the facts; the whole paper is kept as its file.");

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), scope.Zone).DateTime);
        Cover? cover = null;
        if (!string.IsNullOrWhiteSpace(asked.CoveredUntil))
        {
            cover = Cover.Read(asked.CoveredUntil);
            if (cover is null)
                return No("covered_until is a day, 2028-03-14, or a length counted from one, '3 years after 2025-03-14'.");
        }

        // The message's own files, in the order they were attached, which is how the model tells one from another.
        var brought = files.Where(f => f.OfThisMessage).Reverse().ToList();
        List<ConversationFile> chosen = [];
        var named = asked.Attachment?.Trim().Split('/')[^1] ?? "";
        if (string.Equals(named, All, StringComparison.OrdinalIgnoreCase))
        {
            chosen = brought;
        }
        else if (named.Length > 0)
        {
            if (files.FirstOrDefault(f => string.Equals(f.Name, named, StringComparison.OrdinalIgnoreCase)) is not { } one)
                return No(files.Count == 0
                    ? "this conversation has no file attached. Leave attachment out."
                    : $"no attached file is named \"{named}\". Attached here: {string.Join(", ", files.Select(f => f.Name))}.");
            chosen = [one];
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var standing = (await memories.ListAsync(scope.Subject, scope.Plugin, cancellationToken)).Where(m => !m.Private).ToList();
            var held = new Dictionary<ConversationFile, MemoryRecord>();
            foreach (var one in chosen.Count > 0 ? chosen : brought)
                if (await HolderAsync(scope, standing, one.File.Bytes, cancellationToken) is { } holder)
                    held[one] = holder;
            // A message's file goes with what is kept of it though the model does not name it: it reads the pictures, not their names.
            if (named.Length == 0)
            {
                chosen = [.. brought.Where(f => !held.ContainsKey(f))];
                if (chosen.Count > 1)
                    return No($"the message brought {chosen.Count} files: {string.Join(", ", chosen.Select(f => f.Name))}, in that order. Call keep again with "
                        + $"attachment naming the one that goes with these words, or \"{All}\" when they all do.");
                if (chosen.Count == 0 && held.Count > 0 && string.IsNullOrWhiteSpace(asked.AddTo))
                    return No($"{held.First().Key.Name} is kept already, on {ListOf([held.First().Value])}. To add words to it, call keep again with its key as add_to.");
            }
            else if (chosen.FirstOrDefault(held.ContainsKey) is { } again)
            {
                return No($"{again.Name} is kept already, on {ListOf([held[again]])}. To add words to it, call keep again without attachment.");
            }

            var title = Line(asked.Title);
            MemoryRecord? page = null;
            if (!string.IsNullOrWhiteSpace(asked.AddTo))
            {
                page = Named(standing, asked.AddTo.Trim());
                if (page is null)
                    return No(standing.Any(m => m.Page)
                        ? $"no entry has the key \"{asked.AddTo.Trim()}\". Their pages: {ListOf(standing.Where(m => m.Page))}. Leave add_to out to start a new page."
                        : $"no entry has the key \"{asked.AddTo.Trim()}\". Leave add_to out to start a new page.");
            }
            else
            {
                if (title.Length == 0)
                    return No("keep needs title: what the thing or the paper is, such as \"Bosch dishwasher\".");
                if (title.Length > limits.Value.MaxSummaryLength)
                    return No($"the title is {title.Length} characters and the most is {limits.Value.MaxSummaryLength}. Name the thing alone.");
                var same = standing.Where(m => m.Page && PaperMarks.SameThing(m.Summary, title)).Take(Listed).ToList();
                if (same.Count > 0 && Question(scope, "page\n" + string.Join('\n', same.Select(m => m.Key))))
                    return No($"there is a page that may be of the same thing: {ListOf(same)}. To put this on it, call keep again with "
                        + "its key as add_to. If this is another thing, call keep again as before.");
            }

            if (chosen.Count > 0)
            {
                // What a person asks about they have not handed over, and what stands in their memory is theirs to decide.
                if (page is null && scope.Asked is { } message && message.TrimEnd().EndsWith('?') && !Keeping().IsMatch(message)
                    && Question(scope, "asked\n" + chosen[0].File.Attachment.Id))
                    return No("they asked a question about it and did not ask to keep it. Answer the question, and offer to keep it. If they did ask, call keep again as before."
                        + (cover is null ? "" : $" The cover you gave ends on {Day(cover.Until)}{(cover.Until < today ? ", which has passed" : "")}."));

                var marks = PaperMarks.Of(text);
                var like = standing.Where(m => m.Page && PaperMarks.Of(m.Body).MayBeTheSame(marks)).Take(Listed).ToList();
                if (like.Count > 0 && Question(scope, "paper\n" + chosen[0].File.Attachment.Id))
                    return No($"a paper with the same date and amount is kept already, on {ListOf(like)}. If they gave you the same paper twice, "
                        + "tell them it is kept. If this is another paper, call keep again as before.");

                if (rules?.LimitOf(scope.Plugin) is { } limit && holdings.Of(scope.Plugin, scope.Subject, 0).Bytes + chosen.Sum(f => f.File.Attachment.Size) > limit)
                    return No($"their files here take {limit / 1_000_000} MB, the most they may. They have to delete a chat, or something kept with a file, first.");
            }

            List<(MemoryFile File, byte[] Bytes)> added = [];
            var taken = (page?.Files ?? []).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var one in chosen)
            {
                var bytes = one.File.Bytes;
                var name = FreeName(one.Name, taken);
                taken.Add(name);
                added.Add((FileOf("mem_" + Guid.NewGuid().ToString("N"), name, one.File.Attachment, bytes), bytes));
            }

            var words = new StringBuilder(DayLine(today)).Append('\n').Append(text);
            if (cover is not null)
                words.Append("\nCovered until ").Append(Day(cover.Until)).Append(cover.Counted is { } how ? $" ({how})." : ".");
            foreach (var (file, _) in added)
                words.Append('\n').Append(KeptWith(file.Name));
            List<string> notes = [];
            foreach (var (file, bytes) in added.Where(a => a.File is { Kind: TurnAttachment.Document, Scan: false }))
            {
                var pages = DocumentText.Pages(bytes);
                if (pages is null || DocumentText.IsScan(pages))
                    notes.Add($"{file.Name} has no text in it that can be read, so only your words say what it holds. A photo of it would be read.");
                else
                    words.Append("\n\n").Append(ReadLine(file.Name)).Append('\n').Append(DocumentText.Join(pages));
            }

            var isNew = page is null;
            var record = page is null
                ? new MemoryRecord(
                    "m" + Guid.NewGuid().ToString("N")[..16], title, words.ToString(), clock.GetUtcNow(),
                    ConversationKeys.Of(scope.Subject, scope.ConversationId), scope.Plugin, scope.Source, Always: false)
                { Page = true }
                : AsPage(page) with
                {
                    Body = page.Body.Length == 0 ? words.ToString() : page.Body.TrimEnd() + "\n\n" + words,
                    WrittenAt = clock.GetUtcNow(),
                    Hash = null,
                };
            await WriteAsync(scope.Subject, record, added, cancellationToken);
            record = await memories.GetAsync(scope.Subject, scope.Plugin, record.Key, cancellationToken) ?? record;

            if (cover is not null)
                notes.Add(cover.Until <= today
                    ? $"That cover ended on {Day(cover.Until)}."
                    : $"Covered until {Day(cover.Until)}: they are told the evening before.");
            if (cover is not null && cover.Until > today)
                Remind(scope, record, cover.Until);
            var left = brought.Where(f => !chosen.Contains(f) && !held.ContainsKey(f)).Select(f => f.Name).ToList();
            if (left.Count > 0)
                notes.Add($"Not kept: {string.Join(", ", left)}. To keep one, call keep again with add_to {record.Key} and that attachment.");
            return Answer<PageKept>.Of(new PageKept(record, isNew, [.. added.Select(a => a.File)], notes));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Adds what a reading made of the picture <paramref name="fileId"/> to its page as it stands now, with what the second readings
    /// left in doubt. The page as it is then; null when it, or the picture, has gone since.
    /// </summary>
    public async Task<MemoryRecord?> AddReadingAsync(
        string plugin, string subject, string key, string fileId, string text, IReadOnlyList<Doubt> doubts, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { Page: true } page
                || (page.Files ?? []).FirstOrDefault(f => f.Id == fileId) is not { } file)
                return null;

            var body = page.Body.TrimEnd();
            if (WordsAt(body, file.Name) is var (from, to))
                body = body[..from] + Doubt.Marked(body[from..to], doubts) + body[to..];
            var words = new StringBuilder(body);
            if (words.Length > 0)
                words.Append("\n\n");
            words.Append(ReadLine(file.Name)).Append('\n').Append(text);
            if (Doubt.Line(doubts) is { } unsure)
                words.Append('\n').Append(unsure);
            var read = page with
            {
                Body = words.ToString(),
                Files = [.. page.Files!.Select(f => f.Id == fileId ? f with { ReadAt = clock.GetUtcNow() } : f)],
            };
            await memories.WriteAsync(subject, read, cancellationToken);
            return read;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The words the assistant kept with the file <paramref name="name"/>, which its reading is held against; null when there are none.</summary>
    internal static string? WordsWith(string body, string name) => WordsAt(body, name) is var (from, to) ? body[from..to] : null;

    private static (int From, int To)? WordsAt(string body, string name)
    {
        var end = body.LastIndexOf(KeptWith(name), StringComparison.Ordinal);
        if (end < 0)
            return null;
        var start = body.LastIndexOf(AddedLead, end, StringComparison.Ordinal);
        return (start < 0 ? 0 : body.IndexOf('\n', start) + 1, end);
    }

    /// <summary>What the reading of the file <paramref name="name"/> could not be sure of; null when it was, or has not been read.</summary>
    internal static string? DoubtOn(string body, string name)
    {
        var start = body.LastIndexOf(ReadLine(name) + "\n", StringComparison.Ordinal);
        return start < 0 ? null : body[start..].Split("\n\n" + AddedLead, 2)[0].Split('\n').LastOrDefault(l => l.StartsWith(Doubt.Lead, StringComparison.Ordinal));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(keep|kept|save|store|file|remember|add|put|hold on to|note)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Keeping();

    private const string AddedLead = "Added on ";

    private static string DayLine(DateOnly day) => $"{AddedLead}{Day(day)}:";

    private static string KeptWith(string name) => $"Kept with it: {name}.";

    private static string ReadLine(string name) => $"Read from {name}:";

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // An entry the person shared, or a line the assistant saved, becomes a page when something is added to it: what it said stays,
    // and its pictures count as read when a reading had been made of them.
    private static MemoryRecord AsPage(MemoryRecord entry) => entry.Page ? entry : entry with
    {
        Page = true,
        ReadAt = null,
        Files = entry.Files?.Select(f => f with { ReadAt = entry.ReadAt }).ToList(),
    };

    // The entry that holds a file of exactly these bytes; null when none does.
    private async Task<MemoryRecord?> HolderAsync(PageScope scope, IReadOnlyList<MemoryRecord> standing, byte[] bytes, CancellationToken cancellationToken)
    {
        foreach (var entry in standing)
            foreach (var own in (entry.Files ?? []).Where(f => f.Size == bytes.LongLength))
                if (await memories.ReadFileAsync(scope.Subject, scope.Plugin, entry.Key, own.Id, cancellationToken) is { } kept && kept.AsSpan().SequenceEqual(bytes))
                    return entry;
        return null;
    }

    private async Task WriteAsync(string subject, MemoryRecord page, IReadOnlyList<(MemoryFile File, byte[] Bytes)> added, CancellationToken cancellationToken)
    {
        if (added.Count == 0)
        {
            await memories.WriteAsync(subject, page, cancellationToken);
            return;
        }

        var kept = added.ToDictionary(a => a.File.Id, a => a.Bytes, StringComparer.Ordinal);
        foreach (var file in page.Files ?? [])
            if (await memories.ReadFileAsync(subject, page.Plugin, page.Key, file.Id, cancellationToken) is { } own)
                kept[file.Id] = own;
        await memories.WriteWithFilesAsync(subject, page with { Files = [.. page.Files ?? [], .. added.Select(a => a.File)] }, kept, cancellationToken);
    }

    // The end of a cover is no last day of the page: past its last day an entry reads as expired, and the thing is still theirs.
    private void Remind(PageScope scope, MemoryRecord page, DateOnly until)
    {
        var local = until.AddDays(-1).ToDateTime(MemoryProposals.ReminderTime);
        notices.RemindToo(scope.Plugin, scope.Subject, new MemoryReminder
        {
            Key = page.Key,
            Summary = $"the cover on {page.Summary} ends",
            Day = Day(until),
        }, new DateTimeOffset(local, scope.Zone.GetUtcOffset(local)));
    }

    /// <summary>The attachment <paramref name="from"/> as a file of an entry: a document with no text is a scan when its pages can be taken out as pictures.</summary>
    internal static MemoryFile FileOf(string id, string name, TurnAttachment from, byte[] bytes) =>
        new(id, from.Kind, name, from.MimeType, bytes.LongLength,
            Scan: from.Kind == TurnAttachment.Document && DocumentText.Pages(bytes) is { } pages && DocumentText.IsScan(pages)
                && DocumentText.ScanPictures(bytes, 1).Count > 0);

    // Whether the question is put now: the first time in this conversation, and not when the call is made again.
    private bool Question(PageScope scope, string about)
    {
        var asked = $"{scope.Plugin}\n{scope.Subject}\n{scope.ConversationId}\n{about}";
        if (_questioned.TryRemove(asked, out _))
            return false;
        _questioned[asked] = true;
        return true;
    }

    // The entry a key names, or the one page whose title is exactly what was given: a small model gives either.
    private static MemoryRecord? Named(IReadOnlyList<MemoryRecord> standing, string name) =>
        standing.FirstOrDefault(m => string.Equals(m.Key, name, StringComparison.Ordinal))
        ?? (standing.Where(m => m.Page && string.Equals(Line(m.Summary), Line(name), StringComparison.OrdinalIgnoreCase)).ToList() is [var one] ? one : null);

    private static string ListOf(IEnumerable<MemoryRecord> pages) =>
        string.Join("; ", pages.Take(Listed).Select(m => $"\"{m.Summary}\" (key {m.Key})"));

    private static string FreeName(string name, HashSet<string> taken)
    {
        if (!taken.Contains(name))
            return name;
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var n = 2; ; n++)
            if (!taken.Contains($"{stem}-{n}{extension}"))
                return $"{stem}-{n}{extension}";
    }

    private static string Line(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');

    private static Answer<PageKept> No(string why) => Answer<PageKept>.Refused(HarnessErrors.BadRequest, why);
}
