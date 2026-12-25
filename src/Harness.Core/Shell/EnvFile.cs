using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>One variable a <c>.env</c> file sets.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Value">What a program that loads the file gets.</param>
/// <param name="Written">The value as the file writes it, which differs where it holds escapes.</param>
/// <param name="Commented">Whether it stands in a comment, so that the file sets nothing.</param>
internal sealed record EnvVariable(string Name, string Value, string Written, bool Commented = false);

/// <summary>
/// Reads and finds a project's <c>.env</c> files, in the form dotenv's readers share: <c>NAME=value</c>, an optional
/// <c>export</c>, values bare or in quotes, a quoted one over several lines.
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
    public static IReadOnlyList<EnvVariable> Read(string text)
    {
        var variables = new List<EnvVariable>();
        text = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        var at = 0;
        while (at < text.Length)
        {
            var end = EndOfLine(text, at);
            if (Assignment().Match(text[at..end]) is not { Success: true } set)
            {
                at = end + 1;
                continue;
            }

            var from = at + set.Length;
            var commented = set.Groups["comment"].Success;
            var quote = from < end ? text[from] : '\0';
            var close = quote is '"' or '\'' or '`' ? Closing(text, from + 1, quote, commented ? end : text.Length) : -1;
            if (close >= 0)
            {
                var written = text[(from + 1)..close];
                variables.Add(new EnvVariable(set.Groups["name"].Value, quote == '"' ? Unescaped(written) : written, written, commented));
                at = EndOfLine(text, close) + 1;
                continue;
            }

            var line = text[from..end];
            var bare = (line.IndexOf(" #", StringComparison.Ordinal) is >= 0 and var remark ? line[..remark] : line).Trim();
            // Words after an "=" in a comment are a sentence about the variable.
            if (bare.Length > 0 && !(commented && bare.Contains(' ', StringComparison.Ordinal)))
                variables.Add(new EnvVariable(set.Groups["name"].Value, bare, bare, commented));
            at = end + 1;
        }

        return variables;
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

    [GeneratedRegex(@"^\s*(?<comment>#\s*)?(?:export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_.-]*)\s*=[ \t]*")]
    private static partial Regex Assignment();
}
