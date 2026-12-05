using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// Reads a memory entry's pictures with the agent's own model: their text transcribed as written into the entry's body,
/// and the summary replaced by what the pictures are, so a shared screenshot is found by its words. One request with
/// the pictures attached and no tools, never written to a conversation. When it runs is the host's to decide: a phone
/// reads when it is idle, a host when its slot is.
/// </summary>
internal sealed class MemoryReading(ILlmAgent agent, IMemoryStore memories, ILlmImageInput images, IOptions<MemoryOptions> options, TimeProvider clock)
{
    /// <summary>The line the model writes before saying what the pictures are, which marks the summary in its answer.</summary>
    public const string Marker = "It is:";

    /// <summary>What the model is asked. Measured: E2B transcribes phone screenshots nearly exactly with this request.</summary>
    internal const string Request =
        "Transcribe every piece of visible text in the picture exactly as written, line by line. "
        + "Then, on a last line of its own, write \"" + Marker + "\" and what the picture is, in a few words.";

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
        if (!(await images.GetAsync(cancellationToken)).Accepted)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BadRequest, "The model reads no pictures, so the entry cannot be read.");

        var attached = new List<StoredAttachment>();
        foreach (var picture in pictures)
        {
            if (await memories.ReadFileAsync(subject, plugin, key, picture.Id, cancellationToken) is not { } bytes)
                continue;
            attached.Add(new StoredAttachment(
                new TurnAttachment { Id = picture.Id, Kind = picture.Kind, Name = picture.Name, MimeType = picture.MimeType, Size = picture.Size },
                ConversationKeys.ScopeOf(subject), null, bytes));
        }

        var run = await agent.RunAsync(new AgentTurn
        {
            Plugin = plugin,
            ConversationId = $"memory-reading:{Guid.NewGuid():N}",
            UserPrompt = Request,
            Attachments = attached,
            SystemPrompt = System,
            Tools = [],
            Ephemeral = true,
            Unattended = true,
            PromptFamily = family,
        }, cancellationToken);
        if (!run.IsSuccess || run.Value is not { } answer)
            return Answer<MemoryRecord>.Refused(HarnessErrors.BackendUnavailable, "The model could not read the entry now; try again later.");

        var (body, what) = Split(answer.Text);
        var read = entry with
        {
            Body = body,
            Summary = what is { Length: > 0 } ? Cut(what, options.Value.MaxSummaryLength) : entry.Summary,
            ReadAt = clock.GetUtcNow(),
        };
        await memories.WriteAsync(subject, read, cancellationToken);
        return Answer<MemoryRecord>.Of(read);
    }

    /// <summary>The transcription, and what the picture is from the marked last line; the whole answer is the body when no line is marked.</summary>
    internal static (string Body, string? What) Split(string answer)
    {
        var lines = answer.Replace("\r\n", "\n", StringComparison.Ordinal).Trim().Split('\n');
        var marked = Array.FindLastIndex(lines, l => l.TrimStart().StartsWith(Marker, StringComparison.OrdinalIgnoreCase));
        if (marked < 0)
            return (answer.Trim(), null);

        var what = lines[marked].TrimStart()[Marker.Length..].Trim().TrimEnd('.');
        var body = string.Join('\n', lines.Take(marked).Concat(lines.Skip(marked + 1))).Trim();
        return (body, what);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd();
}
