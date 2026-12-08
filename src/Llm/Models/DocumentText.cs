using System.Globalization;
using System.Text;

using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The text of a document a person shared, read from its bytes with PdfPig: each page's text layer in content order,
/// one line per row. Every surface reads the same text from the same file, so a turn, a memory entry and the file
/// space agree on what a document says.
/// </summary>
/// <remarks>
/// A scanned page has no text layer and reads as empty: PdfPig does not render, and a page's picture is not taken here.
/// </remarks>
public static class DocumentText
{
    /// <summary>The media type of a document.</summary>
    public const string Pdf = "application/pdf";

    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();

    /// <summary>Whether <paramref name="bytes"/> are a PDF by their signature, which a PDF writer puts in its first bytes.</summary>
    public static bool IsPdf(ReadOnlySpan<byte> bytes) =>
        bytes[..Math.Min(bytes.Length, 1024)].IndexOf(PdfSignature) >= 0;

    /// <summary>
    /// The text of each page of the PDF <paramref name="bytes"/>, in order, each trimmed; an empty string for a page with
    /// no text layer. Null when the bytes are not a PDF that can be read, or one locked with a password.
    /// </summary>
    public static IReadOnlyList<string>? Pages(byte[] bytes)
    {
        try
        {
            using var document = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            var pages = new List<string>(document.NumberOfPages);
            foreach (var page in document.GetPages())
                pages.Add(Clean(ContentOrderTextExtractor.GetText(page)));
            return pages.Count == 0 ? null : pages;
        }
        catch (Exception)
        {
            // A locked file, or a damaged one, which PdfPig reports through whichever exception its parser reaches first.
            return null;
        }
    }

    /// <summary>Whether a document's <paramref name="pages"/> hold no text at all: a scan.</summary>
    public static bool IsScan(IReadOnlyList<string> pages) => pages.All(p => p.Length == 0);

    /// <summary>The line that names page <paramref name="number"/> above its text.</summary>
    public static string PageLine(int number) => $"--- Page {number} ---";

    /// <summary>Whether <paramref name="line"/> is the line that names a page above its text.</summary>
    public static bool IsPageLine(string line) =>
        line.Length > 13 && line.StartsWith("--- Page ", StringComparison.Ordinal) && line.EndsWith(" ---", StringComparison.Ordinal)
        && int.TryParse(line.AsSpan(9, line.Length - 13), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// <paramref name="pages"/> from the first, each under the line that names it, separated by a blank line; at most
    /// <paramref name="count"/> of them when it is given.
    /// </summary>
    public static string Join(IReadOnlyList<string> pages, int? count = null)
    {
        var text = new StringBuilder();
        var shown = Math.Min(count ?? pages.Count, pages.Count);
        for (var i = 0; i < shown; i++)
        {
            if (i > 0)
                text.Append("\n\n");
            text.Append(PageLine(i + 1));
            if (pages[i].Length > 0)
                text.Append('\n').Append(pages[i]);
        }

        return text.ToString();
    }

    // Line endings as \n, no trailing spaces on a line, and no blank lines at either end.
    private static string Clean(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd());
        return string.Join('\n', lines).Trim('\n');
    }
}
