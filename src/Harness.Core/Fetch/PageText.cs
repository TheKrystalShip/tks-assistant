using System.Net;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Fetch;

/// <summary>
/// Turns a fetched page into the text the model reads.
/// </summary>
internal static partial class PageText
{
    /// <summary>The most characters of a page a result holds; what the model is shown of them is the loop's to cut.</summary>
    public const int MaxChars = 100_000;

    /// <summary>Whether a content type is text <c>webfetch</c> returns: <c>text/*</c> and the structured text types.</summary>
    public static bool IsText(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType)
        && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType is "application/json" or "application/xml" or "application/xhtml+xml"
                or "application/yaml" or "application/x-yaml" or "application/toml");

    /// <summary>The page's title, decoded; null when it has none.</summary>
    public static string? TitleOf(string html)
    {
        var match = TitleTag().Match(html);
        if (!match.Success)
            return null;

        var title = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
        return title.Length == 0 ? null : title;
    }

    /// <summary>
    /// The readable text of <paramref name="html"/>: scripts and styles dropped, block ends kept as
    /// paragraph breaks, tags removed, entities decoded, runs of space and blank lines collapsed.
    /// </summary>
    public static string FromHtml(string html)
    {
        var withoutScripts = ScriptsAndStyles().Replace(html, " ");
        var withBreaks = BlockEnds().Replace(withoutScripts, "\n\n");
        var decoded = WebUtility.HtmlDecode(Tags().Replace(withBreaks, " "));
        var lines = Spaces().Replace(decoded, " ").Split('\n').Select(line => line.Trim());
        return BlankRuns().Replace(string.Join('\n', lines), "\n\n").Trim();
    }

    [GeneratedRegex(@"<(script|style|noscript)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptsAndStyles();

    [GeneratedRegex(@"</(p|div|li|tr|h[1-6])\s*>|<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEnds();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TitleTag();
}
