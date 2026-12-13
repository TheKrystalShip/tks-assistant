using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>A Markdown document to be written into the agent's folder, with the labels and credit it carries.</summary>
/// <param name="Folder">The folder of the agent's folder it goes into; empty for the folder itself.</param>
/// <param name="Name">The name its file is made from (a title; the file name is its words joined by hyphens).</param>
/// <param name="Text">The document's Markdown.</param>
/// <param name="Subject">Its subject label; empty for none.</param>
/// <param name="Kind">Its kind label; empty for none.</param>
/// <param name="Attribution">Where it was adapted from; null for none.</param>
/// <param name="Keys">The keys of the sections it was made of, when it was made of sections.</param>
public sealed record KnowledgeDocumentFile(
    string Folder, string Name, string Text, string Subject, string Kind, FileAttribution? Attribution, IReadOnlyList<string> Keys);

/// <summary>
/// Sections of reference notes written as documents: a folder for each subject (<see cref="General"/> for none), and in it
/// one document for each source and kind of notes, so a label stays exact. Each section is a <c>##</c> heading with its
/// text under the source's title. The move of an earlier version's confirmed sections and the suite's knowledge files are
/// written this way.
/// </summary>
public static class KnowledgeDocuments
{
    /// <summary>The folder of the sections that name no subject.</summary>
    public const string General = "general";

    /// <summary>The documents <paramref name="sections"/> are written as.</summary>
    public static IReadOnlyList<KnowledgeDocumentFile> Of(IEnumerable<KnowledgeSection> sections)
    {
        var all = sections.ToList();
        var kindsOf = all.GroupBy(s => (s.Subject ?? "", s.Group))
            .ToDictionary(g => g.Key, g => g.Select(s => s.Kind ?? "").Distinct(StringComparer.Ordinal).Count());
        return
        [
            .. all.GroupBy(s => (Subject: s.Subject ?? "", s.Group, Kind: s.Kind ?? ""))
                .OrderBy(g => g.Key.Subject, StringComparer.Ordinal).ThenBy(g => g.Key.Group, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Kind, StringComparer.Ordinal)
                .Select(group =>
                {
                    var sorted = group.OrderBy(s => s.WrittenAt).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
                    var source = sorted[0].Source;
                    var name = kindsOf[(group.Key.Subject, group.Key.Group)] > 1 && group.Key.Kind.Length > 0
                        ? $"{group.Key.Group} {group.Key.Kind}"
                        : group.Key.Group;
                    return new KnowledgeDocumentFile(
                        group.Key.Subject.Length == 0 ? General : FileName(group.Key.Subject), name,
                        Render(group.Key.Group, sorted.Select(s => (s.Heading, s.Text))), group.Key.Subject, group.Key.Kind,
                        source is null ? null : new FileAttribution(source.Title, source.Address, source.Licence, source.Attribution),
                        [.. sorted.Select(s => s.Key)]);
                }),
        ];
    }

    /// <summary>A source's sections as one Markdown document: the source's title, then each section under a <c>##</c> heading.</summary>
    public static string Render(string title, IEnumerable<(string Heading, string Text)> sections)
    {
        var text = new System.Text.StringBuilder("# ").Append(title.Trim()).Append("\n\n");
        foreach (var (heading, body) in sections)
            text.Append("## ").Append(heading.Trim()).Append("\n\n").Append(body.Trim()).Append("\n\n");
        return text.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>A file or folder name made from a title: its words joined by hyphens, accents folded, never empty.</summary>
    public static string FileName(string title)
    {
        var name = string.Join('-', KnowledgeSubjects.Words(title));
        if (name.Length > 80)
            name = name[..80].TrimEnd('-');
        return name.Length == 0 ? "notes" : name;
    }
}
