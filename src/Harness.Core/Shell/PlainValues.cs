using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The values of a project's <c>.env</c> files that are plainly no secret, and that much of what a command prints holds: hiding them
/// would take the project's name and its server's address out of every result. All that is left out by what it is stands here.
/// </summary>
internal static partial class PlainValues
{
    /// <summary>Whole values that are common words. One that only begins or ends with such a word is hidden.</summary>
    internal static IReadOnlySet<string> Words { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "127.0.0.1", "development", "production", "postgres", "postgresql", "information", "password",
    };

    /// <summary>The last word of a variable that says its value is no secret: <c>AWS_REGION</c>, <c>dbName</c>.</summary>
    internal static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "REGION", "TZ", "TIMEZONE", "LOCALE", "LANG", "PORT", "HOST", "ENV", "LEVEL", "NAME",
    };

    /// <summary>
    /// Whether the variable's value is shown. <paramref name="project"/> is the project's folder: its name and those of the folders above
    /// it are in every path a command prints.
    /// </summary>
    public static bool Is(string name, string value, string project) =>
        Words.Contains(value)
        || project.Split('/').Contains(value, StringComparer.Ordinal)
        || (NamedPlain(name) && !Addresses.Passwords(value).Any())
        || value.Split(',', StringSplitOptions.TrimEntries).All(address => OfThisMachine().IsMatch(address));

    private static bool NamedPlain(string name)
    {
        var words = Word().Matches(name).Select(w => w.Value).ToList();
        return words.Count > 0 && Names.Contains(words[^1]) && !words.Any(w => OfASecret().IsMatch(w));
    }

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Word();

    [GeneratedRegex("keys?$|secret|token|pass|pwd|cred|auth|private|salt", RegexOptions.IgnoreCase)]
    private static partial Regex OfASecret();

    // An address of this machine, with neither a user nor a query.
    [GeneratedRegex(@"^(?:[a-z][a-z0-9+.-]*://)?(?:(?:[a-z0-9-]+\.)*localhost|127(?:\.[0-9]{1,3}){3}|0\.0\.0\.0|\[?::1\]?)(?::[0-9]{1,5})?(?:/[^\s?#@]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex OfThisMachine();
}

/// <summary>The passwords inside a longer value: one of an address, or of the settings a database is reached with.</summary>
internal static partial class Addresses
{
    /// <summary>The passwords <paramref name="value"/> holds, each as it is written there and as a program reads it.</summary>
    public static IEnumerable<(string Written, string Read)> Passwords(string value) =>
        Password().Matches(value).Select(m => m.Groups["password"].Value.Trim('"', '\''))
            .Where(p => p.Length > 0)
            .Select(p => (p, Uri.UnescapeDataString(p)));

    // "scheme://user:password@host", where the password may hold what an address should have escaped; "user:password@host" as the whole
    // value, which the name of a container's image looks like with its digest; and "Password=…" among settings or in a query.
    [GeneratedRegex(
        @"://[^\s:/?#@]*:(?:(?<password>[^\s/?#]+)@|(?![0-9]+(?:[/?#]|$))(?<password>[^\s@]+)@)"
        + @"|^[^\s:/@]+:(?!//)(?<password>[^\s@][^\s]*)@(?!sha256:)[^\s@]+$"
        + @"|(?:^|[;?&\s])(?:password|passwd|pwd|pass|accountkey|sharedaccesskey)\s*=\s*(?<password>""[^""]*""|'[^']*'|[^\s;&]+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Password();
}
