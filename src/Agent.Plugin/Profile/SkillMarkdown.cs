using System.Text;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Reads an Agent Skills <c>SKILL.md</c> (agentskills.io): YAML frontmatter between <c>---</c> lines
/// holding at least <c>name</c> and <c>description</c>, then markdown instructions.
/// </summary>
/// <remarks>
/// Only the frontmatter's top-level scalars are read: plain, single- and double-quoted, and the
/// folded (<c>&gt;</c>) and literal (<c>|</c>) block forms. A key whose value is a nested mapping
/// (<c>metadata</c>) is skipped, because a skill's other fields are not part of a profile. A list is read
/// for <c>allowed-tools</c>, as a string of names, an inline list or a block list.
/// </remarks>
public static class SkillMarkdown
{
    /// <summary>The skill in <paramref name="text"/>, without reference files; <paramref name="source"/> names the file in a refusal.</summary>
    /// <exception cref="InvalidDataException">The frontmatter is missing, unterminated, or lacks a name or description.</exception>
    public static ProfileSkill Parse(string text, string source)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var at = 0;
        while (at < lines.Length && lines[at].Trim().Length == 0)
            at++;

        if (at >= lines.Length || lines[at].TrimEnd() != "---")
            throw new InvalidDataException($"{source} does not start with a '---' frontmatter block.");

        var end = Array.FindIndex(lines, at + 1, line => line.TrimEnd() == "---");
        if (end < 0)
            throw new InvalidDataException($"{source} has a frontmatter block that is never closed with '---'.");

        var fields = Frontmatter(lines[(at + 1)..end]);
        if (!fields.TryGetValue("name", out var name) || name.Length == 0)
            throw new InvalidDataException($"{source} has no 'name' in its frontmatter.");
        if (!fields.TryGetValue("description", out var description) || description.Length == 0)
            throw new InvalidDataException($"{source} has no 'description' in its frontmatter.");

        return new ProfileSkill
        {
            Name = name,
            Description = description,
            Body = string.Join('\n', lines[(end + 1)..]).Trim(),
            AllowedTools = fields.TryGetValue("allowed-tools", out var allowed) ? Names(allowed) : null,
        };
    }

    // The names in an allowed-tools value: a space- or comma-separated string, or a list written in
    // either YAML form (the block form is joined with spaces by the frontmatter reader).
    private static List<string>? Names(string value)
    {
        var names = value.Trim('[', ']', ' ')
            .Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.Trim('"', '\''))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return names.Count == 0 ? null : names;
    }

    private static Dictionary<string, string> Frontmatter(string[] lines)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '#')
                continue;

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
                continue;

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            var continuation = new List<string>();
            while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                continuation.Add(lines[++i]);

            if (value.Length == 0)
            {
                // A block list ("- a" lines) is kept as its items; any other nested value is not a field
                // of a profile.
                var items = continuation.Select(l => l.Trim()).Where(l => l.StartsWith("- ", StringComparison.Ordinal))
                    .Select(l => l[2..].Trim()).ToList();
                if (items.Count > 0)
                    fields[key] = string.Join(' ', items);
                continue;
            }

            fields[key] = value[0] switch
            {
                '>' or '|' => Block(value, continuation),
                '"' => Quoted(value, '"', continuation),
                '\'' => Quoted(value, '\'', continuation),
                _ => Plain(value, continuation),
            };
        }

        return fields;
    }

    private static string Plain(string first, List<string> continuation)
    {
        var parts = new List<string> { StripComment(first) };
        parts.AddRange(continuation.Select(l => l.Trim()).Where(l => l.Length > 0));
        return string.Join(' ', parts).Trim();
    }

    private static string StripComment(string value)
    {
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment < 0 ? value : value[..comment].TrimEnd();
    }

    private static string Quoted(string first, char quote, List<string> continuation)
    {
        var joined = string.Join(' ', new[] { first }.Concat(continuation.Select(l => l.Trim()).Where(l => l.Length > 0)));
        var result = new StringBuilder();
        for (var i = 1; i < joined.Length; i++)
        {
            var c = joined[i];
            if (c == quote)
            {
                if (quote == '\'' && i + 1 < joined.Length && joined[i + 1] == '\'')
                {
                    result.Append('\'');
                    i++;
                    continue;
                }

                break;
            }

            if (quote == '"' && c == '\\' && i + 1 < joined.Length)
            {
                var escaped = joined[++i];
                result.Append(escaped switch { 'n' => '\n', 't' => '\t', _ => escaped });
                continue;
            }

            result.Append(c);
        }

        return result.ToString();
    }

    private static string Block(string header, List<string> lines)
    {
        var indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        var rows = lines.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart()).ToList();
        while (rows.Count > 0 && rows[^1].Trim().Length == 0)
            rows.RemoveAt(rows.Count - 1);

        if (header[0] == '|')
            return string.Join('\n', rows).Trim();

        // Folded: a line break between two text lines is a space, and a blank line is a line break.
        var folded = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Trim().Length == 0)
            {
                folded.Append('\n');
                continue;
            }

            if (folded.Length > 0 && folded[^1] != '\n')
                folded.Append(' ');
            folded.Append(rows[i].Trim());
        }

        return folded.ToString().Trim();
    }
}
