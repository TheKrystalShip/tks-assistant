using System.Text.RegularExpressions;

namespace TheKrystalShip.Llm.Files;

/// <summary>
/// Text from outside, put inside an element whose closing tag tells the model where it ends: a page, a search result, a
/// file, a command's output, a report.
/// </summary>
/// <remarks>
/// What stands after the element reads as the harness's own words, so text that could close it could speak as the harness.
/// Every element that holds such text takes it through here.
/// </remarks>
public static class Enclosed
{
    /// <summary><paramref name="text"/> with every closing tag of <paramref name="element"/> escaped, however it is spaced or cased.</summary>
    public static string In(string element, string text) =>
        Regex.Replace(text, @"<\s*/\s*(?=" + Regex.Escape(element) + ")", @"<\/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
