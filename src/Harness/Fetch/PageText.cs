using System.Net;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Fetch;

/// <summary>
/// Turns a fetched page into the text the model reads, and cuts a long one to its budget.
/// </summary>
internal static partial class PageText
{
    /// <summary>Whether a content type is text <c>fetch_url</c> returns: <c>text/*</c> and the structured text types.</summary>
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

    /// <summary>
    /// <paramref name="text"/> when it fits <paramref name="budget"/> characters; otherwise its head and
    /// its tail, each cut at a line break where one is near, with a note between them and a footer saying
    /// how much was left out.
    /// </summary>
    public static string HeadAndTail(string text, int budget)
    {
        if (budget < 1 || text.Length <= budget)
            return text;

        var headTarget = budget * 7 / 10;
        var tailTarget = budget - headTarget;

        var headEnd = LineBreakBefore(text, headTarget);
        var tailStart = LineBreakAfter(text, text.Length - tailTarget);
        var omitted = tailStart - headEnd;

        var head = text[..headEnd].TrimEnd();
        var tail = text[tailStart..].TrimStart();
        return $"{head}\n\n[... {omitted} characters omitted ...]\n\n{tail}\n\n"
             + $"[Page of {text.Length} characters; {omitted} in the middle were left out.]";
    }

    // The nearest line break at or before `index` when it keeps most of the target, else `index` itself.
    private static int LineBreakBefore(string text, int index)
    {
        var at = text.LastIndexOf('\n', Math.Max(0, index - 1));
        return at > index / 2 ? at : index;
    }

    // The nearest line break at or after `index` when it is near, else `index` itself.
    private static int LineBreakAfter(string text, int index)
    {
        var at = text.IndexOf('\n', index);
        return at >= 0 && at - index < (text.Length - index) / 2 ? at + 1 : index;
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
