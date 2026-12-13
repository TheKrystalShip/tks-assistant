using System.Text;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// The agent's reference notes on one subject, read whole for a tool of the agent's that names the subject in its result
/// (<c>WithKnowledge</c> in the agent package): the agent knows which subject a call is about (the game a server runs) and
/// which kind of notes it wants, and the harness keeps the notes, so the harness puts them after the result's text. They
/// are the passages of the agent's documents labelled with the subject; a passage that says no kind is read whatever is asked,
/// so a note is reached before anyone has sorted it.
/// </summary>
internal sealed class KnowledgeReader(EmbeddingEngine engine, AgentKnowledge knowledge, string plugin)
{
    /// <summary>The most characters of notes one read answers with; the passages past it are named, not shown.</summary>
    internal const int Budget = 14000;

    /// <summary>How many passages a read showed, as the surface words it.</summary>
    internal static string Counted(int shown) => shown == 1 ? "1 section" : $"{shown} sections";

    /// <summary>
    /// The passages on <paramref name="asked"/> of the kind <paramref name="about"/> and those of no kind (every passage when
    /// <paramref name="about"/> names none), each as its title and text, in document order, the kind's own first, within
    /// <see cref="Budget"/>; with no passage, the sentence that says why (no such subject, and the subjects there are; or
    /// nothing of that kind, and the kinds there are).
    /// </summary>
    public async Task<KnowledgeNotes> NotesAsync(string asked, string? about, CancellationToken cancellationToken)
    {
        await knowledge.FolderAsync(plugin, cancellationToken);
        var subjects = engine.ListSubjects(plugin).Where(s => s.Length > 0).Order(StringComparer.Ordinal).ToList();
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
        var ofSubject = named.SelectMany(n => engine.KnowledgeByLabel(new KnowledgeLabelRequest(plugin, n, null))).ToList();
        var passages = ofSubject
            .Where(p => wanted is null || p.Kind.Length == 0 || p.Kind == wanted)
            .OrderBy(p => p.Kind.Length == 0).ToList();
        if (passages.Count == 0)
            return new KnowledgeNotes(
                $"The notes on {string.Join(", ", named)} hold nothing of the kind \"{about}\". Their kinds are: "
                + string.Join(", ", ofSubject.Select(p => p.Kind).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal)) + ".", 0);

        var text = new StringBuilder();
        var shown = 0;
        foreach (var passage in passages)
        {
            var block = new StringBuilder("## ").Append(passage.Title).Append('\n').Append(passage.Text.Trim()).Append('\n');
            if (passage.Attribution?.Credit is { Length: > 0 } credit)
                block.Append('(').Append(credit).Append(")\n");
            block.Append('\n');
            if (shown > 0 && text.Length + block.Length > Budget)
                break;
            text.Append(block);
            shown++;
        }

        // The passages past the budget are named with their documents, which read opens whole.
        if (shown < passages.Count)
            text.Append($"[{passages.Count - shown} more sections, each document read whole by the read tool: "
                + string.Join("; ", passages.Skip(shown).Select(p => $"{knowledge.DisplayPath(plugin, p.Collection, p.Path)} ({p.Title})").Distinct(StringComparer.Ordinal)) + "]");
        return new KnowledgeNotes(text.ToString().TrimEnd('\n'), shown);
    }
}

/// <summary>A read of the reference notes: the passages as text, or the sentence that says why there are none.</summary>
/// <param name="Text">The passages, or the sentence.</param>
/// <param name="Shown">How many passages the text holds; 0 when it is the sentence.</param>
public sealed record KnowledgeNotes(string Text, int Shown);
