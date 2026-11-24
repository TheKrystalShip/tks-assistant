using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// The pages of a web search the model was pointed at and did not read. <c>web_search</c> gives its results a page
/// at a time and ends a page that has more after it with <see cref="PointerFor"/>; a reply that then says the answer
/// was not found, with that page unread, gave up one call short of it.
/// </summary>
/// <remarks>
/// The wording of a page's opening (<see cref="Opening"/>) and of the pointer is kept here, beside what reads them,
/// so the search and the check cannot drift apart.
/// </remarks>
public static partial class UnreadResults
{
    /// <summary>Shown after the rejected reply, before it is taken back and written again.</summary>
    public const string RetryNotice = "\n\n(Reading the next page of results.)\n\n";

    /// <summary>The opening of a page of results for <paramref name="quotedQuery"/>.</summary>
    public static string Opening(string quotedQuery, int page) =>
        $"<search_results query=\"{quotedQuery}\" page=\"{page.ToString(CultureInfo.InvariantCulture)}\">";

    /// <summary>The line that ends a page with more after it: the call that reads the next.</summary>
    public static string PointerFor(string quotedQuery, int nextPage, int count) =>
        "If these do not answer the question, do not answer yet: "
        + $"call web_search with query \"{quotedQuery}\" and page {nextPage.ToString(CultureInfo.InvariantCulture)} "
        + $"for the next {count.ToString(CultureInfo.InvariantCulture)}.";

    [GeneratedRegex(@"call web_search with query ""(?<query>[^""\n]*)"" and page (?<page>\d+) for the next")]
    private static partial Regex Pointer();

    // A reply that found nothing: "I couldn't find", "I was unable to find", "no information about".
    [GeneratedRegex(
        @"\b(?:could\s*n[o']?t|can\s*n[o']?t|cannot|unable to|was not able to|wasn't able to|did\s*n[o']?t)\s+(?:find|locate|determine|see|get)\b"
        + @"|\bno (?:information|results?|details|mention)\b"
        + @"|\b(?:don't|do not) (?:know|have (?:that|this|any|the) information)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GaveUp();

    /// <summary>
    /// The page the turn's latest search pointed at and the turn never read, when <paramref name="reply"/> says the
    /// answer was not found; null otherwise. <paramref name="byTools"/> is what the turn's tools returned, in order.
    /// </summary>
    public static (string Query, int Page)? In(string reply, string byTools)
    {
        if (!GaveUp().IsMatch(reply))
            return null;

        var pointers = Pointer().Matches(byTools);
        if (pointers.Count == 0)
            return null;

        var last = pointers[^1];
        var query = last.Groups["query"].Value;
        var page = int.Parse(last.Groups["page"].Value, CultureInfo.InvariantCulture);
        return byTools.IndexOf(Opening(query, page), last.Index, StringComparison.Ordinal) >= 0 ? null : (query, page);
    }

    /// <summary>What the model is told when its reply gave up with <paramref name="unread"/> unread.</summary>
    public static string NudgeFor((string Query, int Page) unread) =>
        $"Your reply says the answer was not found, but page {unread.Page.ToString(CultureInfo.InvariantCulture)} of the "
        + $"results for \"{unread.Query}\" is unread. Call web_search with query \"{unread.Query}\" and page "
        + $"{unread.Page.ToString(CultureInfo.InvariantCulture)} now, then answer from what it returns.";
}
