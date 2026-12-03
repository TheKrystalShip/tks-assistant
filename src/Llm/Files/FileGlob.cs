using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// Glob patterns as the file tools take them: <c>*</c> within one name, <c>**</c> across folders, <c>?</c> one character,
/// <c>[abc]</c> one of a set, <c>{a,b}</c> either.
/// </summary>
public static class FileGlob
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The pattern as a regular expression over a whole path or name, compared without regard to case.</summary>
    public static Regex ToRegex(string pattern)
    {
        var regex = new StringBuilder("^");
        var braces = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    var folder = i + 2 < pattern.Length && pattern[i + 2] == '/';
                    regex.Append(folder ? "(?:.*/)?" : ".*");
                    i += folder ? 2 : 1;
                    break;
                case '*':
                    regex.Append("[^/]*");
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                case '{':
                    braces++;
                    regex.Append("(?:");
                    break;
                case '}' when braces > 0:
                    braces--;
                    regex.Append(')');
                    break;
                case ',' when braces > 0:
                    regex.Append('|');
                    break;
                case '[':
                    var close = pattern.IndexOf(']', i + 1);
                    if (close < 0)
                        goto default;
                    var set = pattern[(i + 1)..close].Replace("\\", "\\\\", StringComparison.Ordinal);
                    regex.Append('[').Append(set.StartsWith('!') ? "^" + set[1..] : set).Append(']');
                    i = close;
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        while (braces-- > 0)
            regex.Append(')');
        return new Regex(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    }

    /// <summary>
    /// Whether <paramref name="path"/> (relative to the folder searched) matches <paramref name="regex"/>, built from
    /// <paramref name="pattern"/>: a pattern without <c>/</c> matches the file's name in any folder.
    /// </summary>
    public static bool Matches(Regex regex, string pattern, string path)
    {
        var candidate = pattern.Contains('/') ? path : path[(path.LastIndexOf('/') + 1)..];
        try
        {
            return regex.IsMatch(candidate);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
