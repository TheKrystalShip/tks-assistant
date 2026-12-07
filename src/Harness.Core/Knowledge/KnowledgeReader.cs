using System.Text;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// The agent's confirmed reference notes on one subject, read whole for a tool of the agent's that names the subject in its
/// result (<c>WithKnowledge</c> in the agent package): the agent knows which subject a call is about (the game a server
/// runs) and which kind of notes it wants, and the harness keeps the notes, so the harness puts them after the result's
/// text. A section that says no kind is read whatever is asked, so a note is reached before anyone has sorted it.
/// </summary>
internal sealed class KnowledgeReader(IMemoryStore memories, string plugin)
{
    /// <summary>The most characters of notes one read answers with; the sections past it are named, not shown.</summary>
    internal const int Budget = 14000;

    /// <summary>How many sections a read showed, as the surface words it.</summary>
    internal static string Counted(int shown) => shown == 1 ? "1 section" : $"{shown} sections";

    /// <summary>
    /// The confirmed sections on <paramref name="asked"/> of the kind <paramref name="about"/> and those of no kind (every
    /// section when <paramref name="about"/> names none), each as a heading and its text: the kind's own first, in their
    /// groups and the order they were written, within <see cref="Budget"/>; with no section, the sentence that says why
    /// (no such subject, and the subjects there are; or nothing of that kind, and the kinds there are).
    /// </summary>
    public async Task<KnowledgeNotes> NotesAsync(string asked, string? about, CancellationToken cancellationToken)
    {
        var confirmed = (await memories.ListAsync(MemoryOwners.Knowledge, plugin, cancellationToken))
            .Where(m => m.Knowledge is { Draft: false }).ToList();
        var subjects = confirmed.Select(m => m.Knowledge!.Subject).OfType<string>().Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var named = KnowledgeSubjects.Named(asked, subjects);
        if (named.Count == 0)
        {
            var folded = string.Join(' ', KnowledgeSubjects.Words(asked));
            named = [.. subjects.Where(s => folded.Length > 0 && string.Join(' ', KnowledgeSubjects.Words(s)).Contains(folded, StringComparison.Ordinal))];
        }

        if (named.Count == 0)
            return new KnowledgeNotes(subjects.Count == 0
                ? "There are no reference notes."
                : $"There are no reference notes on \"{asked}\". The notes cover: {string.Join(", ", subjects)}.", 0);

        var wanted = KnowledgeBook.KindOf(about);
        var ofSubject = confirmed.Where(m => named.Contains(m.Knowledge!.Subject ?? "", StringComparer.Ordinal)).ToList();
        var sections = ofSubject
            .Where(m => wanted is null || m.Knowledge!.Kind is null || m.Knowledge.Kind == wanted)
            .OrderBy(m => m.Knowledge!.Kind is null)
            .ThenBy(m => m.Knowledge!.Group, StringComparer.Ordinal).ThenBy(m => m.WrittenAt).ToList();
        if (sections.Count == 0)
            return new KnowledgeNotes(
                $"The notes on {string.Join(", ", named)} hold nothing of the kind \"{about}\". Their kinds are: "
                + string.Join(", ", ofSubject.Select(m => m.Knowledge!.Kind).OfType<string>().Distinct(StringComparer.Ordinal)) + ".", 0);

        var text = new StringBuilder();
        var shown = 0;
        foreach (var section in sections)
        {
            var block = new StringBuilder("## ").Append(section.Summary).Append('\n').Append(section.Body.Trim()).Append('\n');
            if (section.Knowledge!.Source?.Attribution is { Length: > 0 } attribution)
                block.Append('(').Append(attribution).Append(")\n");
            block.Append('\n');
            if (shown > 0 && text.Length + block.Length > Budget)
                break;
            text.Append(block);
            shown++;
        }

        // The sections past the budget are named with their keys, which <c>recall</c> reads one whole by.
        if (shown < sections.Count)
            text.Append($"[{sections.Count - shown} more sections, each read whole by {BaseTools.Recall} with its key: "
                + string.Join("; ", sections.Skip(shown).Select(s => $"{s.Key} ({s.Summary})")) + "]");
        return new KnowledgeNotes(text.ToString().TrimEnd('\n'), shown);
    }
}

/// <summary>A read of the reference notes: the sections as text, or the sentence that says why there are none.</summary>
/// <param name="Text">The sections, or the sentence.</param>
/// <param name="Shown">How many sections the text holds; 0 when it is the sentence.</param>
public sealed record KnowledgeNotes(string Text, int Shown);
