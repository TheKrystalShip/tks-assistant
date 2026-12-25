using System.Globalization;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// Reads a memory entry's pictures with the agent's own model: their text transcribed as written into the entry's body,
/// the summary replaced by what the pictures are, so a shared screenshot is found by its words, and the date of what they
/// say happens (a flight, a booking) proposed as the entry's last day. One request with the pictures attached and no
/// tools, never written to a conversation. When it runs is the host's to decide: a phone reads when it is idle, a host
/// when its slot is.
/// <para>
/// A model that cannot make out a number writes a believable one, so each picture is then asked for its numbers alone, and the ones
/// the transcription does not hold are written under it as unsure (<see cref="Doubt"/>).
/// </para>
/// <para>
/// A page (<see cref="MemoryRecord.Page"/>) has each picture read by itself and the reading added under what stands, with its title
/// left as it is and no day proposed, since a page has no last day.
/// </para>
/// </summary>
internal sealed class MemoryReading(
    ILlmAgent agent, IMemoryStore memories, PictureReading reading, IOptions<MemoryOptions> options, TurnZone zones, TimeProvider clock,
    PageBook pages, IOptions<HarnessOptions> harness)
{
    /// <summary>The line the model writes before saying what the pictures are, which marks the summary in its answer.</summary>
    public const string Marker = "It is:";

    /// <summary>The line the model ends with when the pictures write the date of something that happens.</summary>
    public const string DayMarker = "Day:";

    /// <summary>
    /// What the model is asked, on <paramref name="today"/> in the person's zone, which gives a date written without its
    /// year its year. Measured on E2B: phone screenshots transcribed nearly exactly, a boarding pass's and a booking's day
    /// found, and no day written for a picture that names none, a chat's "tonight" included.
    /// </summary>
    internal static string RequestOn(DateOnly today) =>
        "Transcribe every piece of visible text in the picture exactly as written, line by line. "
        + "Then, on a line of its own, write \"" + Marker + "\" and what the picture is, in a few words. "
        + "When the picture writes the date of something that happens (a flight, a booking, an appointment, a ticket's end), "
        + "write on a last line \"" + DayMarker + "\" and that date as yyyy-mm-dd; a date written without its year is in the "
        + "year ahead of today, " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".";

    /// <summary>
    /// The prompt family of a reading a turn waits on: one of its own, so that it does not take the slot that holds the conversation it is
    /// read for, which would be read again from the start for the answer.
    /// </summary>
    public const string Family = "memory-reading";

    /// <summary>The system prompt of the reading: who reads, and that the answer is the reading alone.</summary>
    internal const string System =
        "You read pictures a person kept, so they can find them later by their words. Answer with the reading alone.";

    public async Task<Answer<MemoryRecord>> ReadAsync(
        string plugin, string subject, string key, string? family, CancellationToken cancellationToken)
    {
        if (await memories.GetAsync(subject, plugin, key, cancellationToken) is not { } entry)
            return Answer<MemoryRecord>.Refused(HarnessErrors.NotFound, "There is no such memory.");
        if (entry.Private)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "The entry is private: its pictures are sealed, and nothing here reads them.");
        var pictures = entry.Page ? entry.UnreadPictures : [.. (entry.Files ?? []).Where(f => f.IsPicture)];
        if (pictures.Count == 0)
            return Answer<MemoryRecord>.Of(entry);
        if (!await reading.ReadsAsync(cancellationToken))
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "There is no image reader, so the entry cannot be read.");

        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        if (entry.Page)
            return await ReadPageAsync(plugin, subject, entry, pictures, today, family, cancellationToken);

        var attached = new List<StoredAttachment>();
        foreach (var picture in pictures)
        {
            if (await memories.ReadFileAsync(subject, plugin, key, picture.Id, cancellationToken) is not { } bytes)
                continue;
            attached.AddRange(Attached(subject, picture, bytes));
        }

        if (await AskAsync(plugin, RequestOn(today), attached, family, cancellationToken) is not { } answer)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BackendUnavailable, Unread);

        var (body, what, day) = Split(answer);
        var doubts = await DoubtsAsync(plugin, attached, body, family, cancellationToken);
        if (Doubt.Line(doubts) is { } unsure)
            body += "\n" + unsure;
        var read = entry with
        {
            Body = body,
            Summary = what is { Length: > 0 } ? Cut(what, options.Value.MaxSummaryLength) : entry.Summary,
            ReadAt = clock.GetUtcNow(),
            // A day already past proposes nothing, nor the day the entry already holds until.
            ProposedDay = day is { } found && found >= today && found != entry.Until ? found : null,
        };
        await memories.WriteAsync(subject, read, cancellationToken);
        return Answer<MemoryRecord>.Of(read);
    }

    /// <summary>What a reading that did not come about is answered with.</summary>
    private const string Unread = "The model could not read the entry now; try again later.";

    // Each picture of a page nobody has read, one after another, so that one that fails leaves the ones before it read.
    private async Task<Answer<MemoryRecord>> ReadPageAsync(
        string plugin, string subject, MemoryRecord page, IReadOnlyList<MemoryFile> pictures, DateOnly today, string? family,
        CancellationToken cancellationToken)
    {
        foreach (var picture in pictures)
        {
            if (await memories.ReadFileAsync(subject, plugin, page.Key, picture.Id, cancellationToken) is not { } bytes)
                continue;
            var attached = Attached(subject, picture, bytes);
            if (await AskAsync(plugin, RequestOn(today), attached, family, cancellationToken) is not { } answer)
                return Answer<MemoryRecord>.Refused(HarnessErrors.BackendUnavailable, Unread);

            var (text, what, _) = Split(answer);
            List<Doubt> doubts = [];
            doubts.AddRange(await DoubtsAsync(plugin, attached, text, family, cancellationToken));
            if (PageBook.WordsWith(page.Body, picture.Name) is { } words)
                doubts.AddRange(Doubt.Between(words, text));
            if (what is not null)
                text = $"{what}.\n{text}";
            if (await pages.AddReadingAsync(plugin, subject, page.Key, picture.Id, text, doubts, cancellationToken) is not { } read)
                return Answer<MemoryRecord>.Refused(HarnessErrors.NotFound, "There is no such memory.");
            page = read;
        }

        return Answer<MemoryRecord>.Of(page);
    }

    // The numbers the pictures give when they are asked for them that the reading does not hold.
    private async Task<IReadOnlyList<Doubt>> DoubtsAsync(
        string plugin, IReadOnlyList<StoredAttachment> pictures, string text, string? family, CancellationToken cancellationToken)
    {
        List<Doubt> doubts = [];
        // A picture with no digit in it has no number to be wrong about.
        for (var i = 0; i < harness.Value.MemorySecondReadings && text.Any(char.IsAsciiDigit); i++)
        {
            if (await AskAsync(plugin, Doubt.Request, pictures, family, cancellationToken) is not { } answer)
                break;
            doubts.AddRange(Doubt.In(answer, text));
        }

        return doubts;
    }

    // A kept picture as the request carries it, or each page of a kept scan.
    private static IReadOnlyList<StoredAttachment> Attached(string subject, MemoryFile file, byte[] bytes)
    {
        IEnumerable<ScanPicture> pictures = file.Scan
            ? DocumentText.ScanPictures(bytes, AttachmentMessage.MaxScanPages)
            : [new ScanPicture(1, file.MimeType, bytes)];
        return [.. pictures.Select(p => new StoredAttachment(
            new TurnAttachment { Id = file.Id, Kind = TurnAttachment.Image, Name = file.Name, MimeType = p.MimeType, Size = p.Bytes.LongLength },
            ConversationKeys.ScopeOf(subject), null, p.Bytes))];
    }

    // One request with the pictures and no tools; its answer without a loop it ended in, or null when there was none.
    private async Task<string?> AskAsync(
        string plugin, string request, IReadOnlyList<StoredAttachment> pictures, string? family, CancellationToken cancellationToken)
    {
        var run = await agent.RunAsync(new AgentTurn
        {
            Plugin = plugin,
            ConversationId = $"memory-reading:{Guid.NewGuid():N}",
            UserPrompt = request,
            Attachments = pictures,
            SystemPrompt = System,
            Tools = [],
            Ephemeral = true,
            Unattended = true,
            PromptFamily = family,
            MaxReplyTokens = harness.Value.MemoryReadingTokens,
        }, cancellationToken);
        return run.IsSuccess && run.Value is { } answer ? RepetitionWatch.WithoutLoop(answer.Text) : null;
    }

    /// <summary>
    /// The transcription, what the picture is from the line marked <see cref="Marker"/>, and the day from a last line marked
    /// <see cref="DayMarker"/>. The whole answer but a day's line is the body when no line is marked; a day's line that holds
    /// no <c>yyyy-MM-dd</c> date gives no day.
    /// </summary>
    internal static (string Body, string? What, DateOnly? Day) Split(string answer)
    {
        var lines = answer.Replace("\r\n", "\n", StringComparison.Ordinal).Trim().Split('\n').ToList();
        DateOnly? day = null;
        if (lines[^1].TrimStart().StartsWith(DayMarker, StringComparison.OrdinalIgnoreCase))
        {
            day = DayOf(lines[^1].TrimStart()[DayMarker.Length..]);
            lines.RemoveAt(lines.Count - 1);
        }

        var marked = lines.FindLastIndex(l => l.TrimStart().StartsWith(Marker, StringComparison.OrdinalIgnoreCase));
        if (marked < 0)
            return (string.Join('\n', lines).Trim(), null, day);

        var what = lines[marked].TrimStart()[Marker.Length..].Trim().TrimEnd('.');
        var body = string.Join('\n', lines.Take(marked).Concat(lines.Skip(marked + 1))).Trim();
        return (body, what, day);
    }

    private static DateOnly? DayOf(string text) =>
        DateOnly.TryParseExact(text.Trim().TrimEnd('.'), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd();
}
