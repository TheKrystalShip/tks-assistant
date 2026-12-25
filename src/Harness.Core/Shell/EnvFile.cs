using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>One variable a <c>.env</c> file sets.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Value">What a program that loads the file gets.</param>
/// <param name="Written">The value as the file writes it, which differs where it holds escapes.</param>
/// <param name="Unset">
/// Whether no program gets it by this name: it stands in a comment, or it is what another program reads in the same line, or a part
/// of the value.
/// </param>
internal sealed record EnvVariable(string Name, string Value, string Written, bool Unset = false);

/// <summary>
/// Reads and finds a project's <c>.env</c> files, in the form dotenv's readers and a shell share: <c>NAME=value</c>, an optional
/// <c>export</c>, values bare or in quotes, a quoted one over several lines. Where they read a line differently, each reading of its
/// value is given.
/// </summary>
internal static partial class EnvFile
{
    // Folders nobody keeps a project's own settings in, and that hold many files.
    private static readonly HashSet<string> Passed = new(StringComparer.Ordinal)
    {
        ".git", "node_modules", ".venv", "venv", "__pycache__", "bin", "obj",
    };

    private static readonly string[] Templates = [".example", ".sample", ".template", ".dist"];

    /// <summary>Whether a file of this name holds a project's variables: <c>.env</c>, <c>.env.local</c>, <c>staging.env</c>.</summary>
    public static bool Is(string name) =>
        !IsTemplate(name)
        && (name == ".env" || name.StartsWith(".env.", StringComparison.Ordinal) || name.EndsWith(".env", StringComparison.Ordinal));

    /// <summary>Whether a file of this name shows what a <c>.env</c> file is to hold, for everyone to read.</summary>
    public static bool IsTemplate(string name) =>
        name.Contains(".env", StringComparison.Ordinal) && Templates.Any(t => name.EndsWith(t, StringComparison.Ordinal));

    /// <summary>
    /// The <c>.env</c> files and their templates under <paramref name="root"/>, those nearest to it first, looking into at most
    /// <paramref name="most"/> folders. <paramref name="whole"/> says whether that was all of them.
    /// </summary>
    public static List<string> Under(string root, int most, out bool whole)
    {
        var found = new List<string>();
        var folders = new Queue<string>([root]);
        for (var looked = 0; folders.Count > 0 && looked < most; looked++)
        {
            try
            {
                foreach (var entry in new DirectoryInfo(folders.Dequeue()).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    if (entry is DirectoryInfo folder)
                    {
                        // A link may lead out of the project or back into it.
                        if (folder.LinkTarget is null && !Passed.Contains(folder.Name))
                            folders.Enqueue(folder.FullName);
                    }
                    else if (Is(entry.Name) || IsTemplate(entry.Name))
                    {
                        found.Add(entry.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder this account may not list, or one removed meanwhile: a command of the same account reads no more of it.
            }
        }

        whole = folders.Count == 0;
        return found;
    }

    /// <summary>
    /// The variables <paramref name="text"/> sets, in its order. One in a comment that is an assignment and nothing else is among
    /// them: it was a value once, and may still be one elsewhere.
    /// </summary>
    public static IReadOnlyList<EnvVariable> Read(string text) => Read(text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal), MostWithin);

    // How many times an assignment is read within the value of another.
    private const int MostWithin = 3;

    private static List<EnvVariable> Read(string text, int within)
    {
        var variables = new List<EnvVariable>();
        var (at, starts, commented) = (0, true, false);
        while (at < text.Length)
        {
            var end = EndOfLine(text, at);
            var set = (starts ? Assignment() : Another()).Match(text[at..end]);
            if (!set.Success)
            {
                (at, starts) = (end + 1, true);
                continue;
            }

            if (starts)
                commented = set.Groups["comment"].Success;
            var name = set.Groups["name"].Value;
            var from = at + set.Length;
            var quote = from < end ? text[from] : '\0';
            var close = quote is '"' or '\'' or '`' ? Closing(text, from + 1, quote, commented ? end : text.Length) : -1;
            if (close >= 0)
            {
                var written = text[(from + 1)..close];
                variables.Add(new EnvVariable(name, quote == '"' ? Unescaped(written) : written, written, commented));
                // Where the value runs over a line that is an assignment itself, its quote may be one left open, closed by the next one's.
                if (within > 0 && AnotherLine(text, from, close) is >= 0 and var line)
                    variables.AddRange(Read(text[line..EndOfLine(text, close)], within - 1).Select(v => v with { Unset = true }));
                (at, starts) = (close + 1, false);
                continue;
            }

            var rest = text[from..end];
            var bare = Remark().Match(rest) is { Success: true } remark ? rest[..remark.Index] : rest;
            var read = Bare(bare, set.Groups["export"].Success, out var length);
            // Words after an "=" in a comment are a sentence about the variable, or an old value with a remark behind it.
            if (commented && read.Count > 0 && read[0].Contains(' ', StringComparison.Ordinal))
            {
                if (read[0].Split(' ')[0] is var old && old.Any(char.IsAsciiDigit))
                    variables.Add(new EnvVariable(name, old, old, Unset: true));
                (at, starts) = (end + 1, true);
            }
            else
            {
                variables.AddRange(read.Select((value, i) => new EnvVariable(name, value, value, commented || i > 0)));
                (at, starts) = (from + length, false);
            }
        }

        return variables;
    }

    // What is read as a value without quotes, the first being what the file sets it to; and where on its line another may begin.
    private static List<string> Bare(string text, bool exported, out int length)
    {
        length = text.Length;
        var whole = text.Trim();
        var read = new List<string> { whole };
        // A shell ends it at a ";", and at a blank, where it reads the next assignment.
        if (NextCommand().Match(text) is { Success: true } next)
        {
            length = next.Index;
            var first = text[..next.Index].Trim();
            // Behind an "export" that is what it is, and so it is where nothing else stands behind the ";".
            read.Insert(exported || next.Groups["export"].Success || text[(next.Index + 1)..].Trim().Length == 0 ? 0 : 1, first);
        }

        if (exported && whole.IndexOf(' ', StringComparison.Ordinal) is > 0 and var word)
            read.Add(whole[..word]);

        // A shell takes a backslash away, and what it stands before as it is.
        if (whole.Contains('\\', StringComparison.Ordinal))
            read.Add(Escape().Replace(whole, "$1"));

        // Some end it at a "#" with no blank before it, and a quote that nothing closes is no part of the value to all.
        if (whole.IndexOf('#', StringComparison.Ordinal) is > 0 and var remark)
            read.Add(whole[..remark]);
        if (whole.Length > 0 && whole[0] is '"' or '\'' or '`')
            read.Add(whole[1..].Trim());
        return [.. read.Where(r => r.Length > 0).Distinct(StringComparer.Ordinal)];
    }

    // Where the first line begins that lies in the value and sets a variable; -1 for none.
    private static int AnotherLine(string text, int from, int close)
    {
        for (var at = EndOfLine(text, from) + 1; at <= close; at = EndOfLine(text, at) + 1)
            if (Assignment().IsMatch(text[at..EndOfLine(text, at)]))
                return at;
        return -1;
    }

    private static int EndOfLine(string text, int from) => text.IndexOf('\n', from) is >= 0 and var end ? end : text.Length;

    // Where the quote opened before from closes, short of until; -1 when it does not.
    private static int Closing(string text, int from, char quote, int until)
    {
        for (var i = from; i < until; i++)
        {
            if (quote == '"' && text[i] == '\\')
                i++;
            else if (text[i] == quote)
                return i;
        }

        return -1;
    }

    private static string Unescaped(string written)
    {
        if (!written.Contains('\\', StringComparison.Ordinal))
            return written;
        var text = new StringBuilder(written.Length);
        for (var i = 0; i < written.Length; i++)
        {
            if (written[i] != '\\' || i + 1 == written.Length)
            {
                text.Append(written[i]);
                continue;
            }

            i++;
            text.Append(written[i] switch { 'n' => "\n", 'r' => "\r", 't' => "\t", '"' or '\\' or '$' or '`' => written[i].ToString(), var other => "\\" + other });
        }

        return text.ToString();
    }

    [GeneratedRegex(@"^\s*(?<comment>#[#\s]*)?(?<export>(?:export|readonly|declare|typeset|set)\s+(?:-\w+\s+)*)?(?<quote>[""']?)(?<name>[A-Za-z0-9_][A-Za-z0-9_.-]*)\k<quote>\s*=[ \t]*")]
    private static partial Regex Assignment();

    // One behind another on the same line.
    [GeneratedRegex(@"^(?:\s*;)?\s*(?<export>export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)=")]
    private static partial Regex Another();

    [GeneratedRegex(@";(?=\s*(?<export>export\s)|\s|$)|\s(?=\s*(?<export>export\s+)?[A-Za-z_][A-Za-z0-9_]*=)")]
    private static partial Regex NextCommand();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex Escape();

    [GeneratedRegex(@"\s#")]
    private static partial Regex Remark();
}
