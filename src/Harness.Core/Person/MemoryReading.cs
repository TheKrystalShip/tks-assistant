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
/// </summary>
internal sealed class MemoryReading(
    ILlmAgent agent, IMemoryStore memories, PictureReading reading, IOptions<MemoryOptions> options, TurnZone zones, TimeProvider clock)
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
        var pictures = (entry.Files ?? []).Where(f => f.Kind == TurnAttachment.Image).ToList();
        if (pictures.Count == 0)
            return Answer<MemoryRecord>.Of(entry);
        if (!await reading.ReadsAsync(cancellationToken))
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "There is no image reader, so the entry cannot be read.");

        var attached = new List<StoredAttachment>();
        foreach (var picture in pictures)
        {
            if (await memories.ReadFileAsync(subject, plugin, key, picture.Id, cancellationToken) is not { } bytes)
                continue;
            attached.Add(new StoredAttachment(
                new TurnAttachment { Id = picture.Id, Kind = picture.Kind, Name = picture.Name, MimeType = picture.MimeType, Size = picture.Size },
                ConversationKeys.ScopeOf(subject), null, bytes));
        }

        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var run = await agent.RunAsync(new AgentTurn
        {
            Plugin = plugin,
            ConversationId = $"memory-reading:{Guid.NewGuid():N}",
            UserPrompt = RequestOn(today),
            Attachments = attached,
            SystemPrompt = System,
            Tools = [],
            Ephemeral = true,
            Unattended = true,
            PromptFamily = family,
        }, cancellationToken);
        if (!run.IsSuccess || run.Value is not { } answer)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BackendUnavailable, "The model could not read the entry now; try again later.");

        var (body, what, day) = Split(answer.Text);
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
