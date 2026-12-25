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

    /// <summary>
    /// The last word of a variable that says its value is no secret, whatever it looks like: <c>AWS_REGION</c>, <c>dbName</c>,
    /// <c>OPENAI_MODEL</c>.
    /// </summary>
    internal static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "REGION", "TZ", "TIMEZONE", "LOCALE", "LANG", "PORT", "HOST", "ENV", "LEVEL", "NAME",
        "DB", "DATABASE", "USER", "USERNAME", "BUCKET", "DRIVER", "MODULE", "APP", "MODEL", "VERSION", "FORMAT", "TITLE", "DIR", "PATH",
    };

    /// <summary>The words of a variable's name that say its value is a secret, though it may be as plain as "invoices".</summary>
    internal static IReadOnlySet<string> Secrets { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AUTH", "CRED", "CREDS", "DSN", "PW", "PIN", "OTP", "CODE", "PHRASE", "SALT", "PEPPER", "SEED", "MNEMONIC", "WEBHOOK", "COOKIE", "HMAC", "CIPHER", "SIGNING", "ENCRYPTION", "ANSWER", "JWT", "SESSION", "RCON",
    };

    /// <summary>
    /// Whether the variable's value is shown. <paramref name="project"/> is the project's folder: its name and those of the folders above
    /// it are in every path a command prints.
    /// </summary>
    public static bool Is(string name, string value, string project)
    {
        if (Words.Contains(value) || project.Split('/').Contains(value, StringComparer.Ordinal))
            return true;
        var values = value.Split(',', StringSplitOptions.TrimEntries);
        if (values.All(address => OfThisMachine().IsMatch(address)))
            return true;

        return !NamesASecret(name) && (values.All(IsPlain)
            || (Word().Matches(name).LastOrDefault() is { } last && Names.Contains(last.Value) && !value.Contains("://", StringComparison.Ordinal) && !IsRandom(value, LongInAName) && !Addresses.Passwords(value).Any()));
    }

    /// <summary>Whether a word of the variable's name says that its value is a secret.</summary>
    public static bool NamesASecret(string name) => Word().Matches(name).Any(w => Secrets.Contains(w.Value) || OfASecret().IsMatch(w.Value));

    /// <summary>
    /// The long random parts of a value, which may be printed alone: one of several keys, the key behind "Bearer", the last part of a
    /// webhook's path.
    /// </summary>
    public static IEnumerable<string> Keys(string value) => AKey().Matches(value).Select(m => m.Value).Where(k => k.Length < value.Length && IsRandom(k, LongInAKey));

    private const int LongInAKey = 16;

    // How many letters and digits in a row are no name any more: in a value whose variable says what it is, in an address, whose path may
    // be a key, and anywhere where letters and digits take turns as they do in "a7f3c2", and not in "shop2024prod".
    private const int LongInAName = 16;
    private const int LongInAnAddress = 10;
    private const int LongInTurns = 10;
    private const int Turns = 4;

    // How long a word is at most, of how many one is made as "shopSettings" is, and how many consonants stand in a row in one.
    private const int LongestWord = 15;
    private const int MostInAWord = 4;

    // A word, a name made of words as "shop.settings" and "uploads/files" are, or an address with neither a user nor a query.
    internal static bool IsPlain(string value) =>
        value.Split('.', '/', '-', '_').All(w => w.Length == 0 || IsWord(w)) || (PlainAddress().IsMatch(value) && !IsRandom(value, LongInAnAddress));

    private static bool IsWord(string text)
    {
        var words = Word().Matches(text);
        return text.All(char.IsAsciiLetter) && words.Count <= MostInAWord && words.All(w => w.Length <= LongestWord && (w.Length > 1 || words.Count == 1)) && !Consonants().IsMatch(text);
    }

    /// <summary>Whether a text holds as many letters and digits in a row that are no word.</summary>
    internal static bool IsRandom(string text, int length) => Run().Matches(text).Any(r =>
        (r.Length >= length && !IsWord(r.Value)) || (r.Length >= LongInTurns && Turn().Count(r.Value) >= Turns));

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Word();

    [GeneratedRegex("[A-Za-z0-9]+")]
    private static partial Regex Run();

    [GeneratedRegex("[A-Za-z0-9_+=~-]{12,}")]
    private static partial Regex AKey();

    [GeneratedRegex("[A-Za-z]+|[0-9]+")]
    private static partial Regex Turn();

    [GeneratedRegex("[^aeiouy]{5}", RegexOptions.IgnoreCase)]
    private static partial Regex Consonants();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://[^\s/?#@]+(?:/[^\s?#@]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainAddress();

    [GeneratedRegex("keys?$|secret|token|pass|pwd|credential|private|auth$|^oauth", RegexOptions.IgnoreCase)]
    private static partial Regex OfASecret();

    // An address of this machine, with neither a user nor a query.
    [GeneratedRegex(@"^(?:[a-z][a-z0-9+.-]*://)?(?:(?:[a-z0-9-]+\.)*localhost|127(?:\.[0-9]{1,3}){3}|0\.0\.0\.0|\[?::1\]?)(?::[0-9]{1,5})?(?:/[^\s?#@]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex OfThisMachine();
}

/// <summary>The passwords inside a longer value: one of an address, a key in its query, or one of the settings a database is reached with.</summary>
internal static partial class Addresses
{
    /// <summary>The passwords <paramref name="value"/> holds, each as it is written there and as a program reads it.</summary>
    public static IEnumerable<(string Written, string Read)> Passwords(string value) =>
        Password().Matches(value).Select(m => m.Groups["password"].Value.Trim('"', '\''))
            // A user without a password is mostly a name, as in "ssh://git@…", and may be a key.
            .Concat(Users().Matches(value).Select(m => m.Groups["user"].Value).Where(u => PlainValues.IsRandom(u, LeastInAKey)))
            .Concat(Queries().Matches(value).Select(m => m.Groups["key"].Value).Where(k => !PlainValues.IsPlain(k)))
            .Where(p => p.Length > 0)
            .Select(p => (p, Uri.UnescapeDataString(p)));

    private const int LeastInAKey = 12;

    // "scheme://user:password@host", where the password may hold what an address should have escaped; "user:password@host" as the whole
    // value, which the name of a container's image looks like with its digest; and "Password=…" among settings or in a query, where a comma ends it
    // in front of the next setting alone.
    [GeneratedRegex(
        @"://[^\s:/?#@]*:(?:(?<password>[^\s/?#]+)@|(?![0-9]+(?:[/?#]|$))(?<password>[^\s@]+)@)"
        + @"|^[^\s:/@]+:(?!//)(?<password>[^\s@][^\s]*)@(?!sha256:)[^\s@]+$"
        + @"|(?:^|[,;?&\s])(?:password|passwd|pwd|pass|accountkey|sharedaccesskey)\s*=\s*(?<password>""[^""]*""|'[^']*'|[^\s;&]+?(?=,\s*[a-z][\w. ]*=|[\s;&]|$))",
        RegexOptions.IgnoreCase)]
    private static partial Regex Password();

    [GeneratedRegex(@"://(?<user>[^\s:/?#@]+)@")]
    private static partial Regex Users();

    // "?token=…", "&api_key=…", "&X-Amz-Signature=…".
    [GeneratedRegex(@"[?&][\w.-]*(?:token|key|sig|signature|secret)=(?<key>[^\s&#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Queries();
}
