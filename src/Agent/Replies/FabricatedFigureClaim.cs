using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that reports a figure no tool gave it this turn.
/// </summary>
/// <remarks>
/// <para>
/// A model retypes measured values into its prose, and it does not always retype them correctly.
/// Measured on <c>gemma4:12b</c> against a server configured <c>8211/udp|27015/udp</c>: asked for its
/// port, it answers correctly one time in three and otherwise reports <c>21075</c>, <c>17015</c> or
/// <c>21015</c> — values that appear in no configuration anywhere. The tool call is right, its result is
/// right, and the digits change on the way into the sentence. A wrong figure reads exactly as
/// confidently as the right one, and the reader is the only check.
/// </para>
/// <para>
/// So the test is not whether a figure is plausible but whether it was <b>in front of the model</b>:
/// every substantial run of digits in the reply has to appear somewhere in what the turn was given
/// (<see cref="MeasuredValues"/>).
/// </para>
/// <para>
/// <b>Only ask it of a turn that called a tool.</b> A turn that called none is answering from the
/// model's own knowledge, where a well-known default is a fair answer to a general question.
/// </para>
/// </remarks>
public static partial class FabricatedFigureClaim
{
    /// <summary>
    /// The shortest run of digits worth checking.
    /// </summary>
    /// <remarks>
    /// Four, because that is where measured values start and derived ones stop. Ports, versions, years
    /// and byte counts run four digits or more; the numbers a reply computes rather than copies — a
    /// count, a percentage, "the third one" — are one to three, and checking those would flag arithmetic
    /// the model is entitled to do.
    /// </remarks>
    private const int SignificantDigits = 4;

    /// <summary>
    /// Appended when the figures are still unbacked after the turn was given another attempt. It names
    /// no correct value because none is known; saying which is wrong is the reader's only way to catch it.
    /// </summary>
    public const string Correction =
        "\n\n**Correction — one or more figures above are not from any tool result in this turn.** "
        + "I may have mistyped a measured value. Ask me again and I will read it back fresh rather "
        + "than repeat it.";

    /// <summary>
    /// Shown in place of <see cref="Correction"/> when the turn re-prompts itself, so the attempt that
    /// follows reads as a second attempt rather than as more of the first.
    /// </summary>
    public const string RetryNotice =
        "\n\n*(Correction — I quoted a figure that was not in the tool's answer. Reading it again.)*\n\n";

    /// <summary>
    /// The model-facing half: names the unbacked figures and requires the reply to be rebuilt from the
    /// tool output. The values are quoted back because a nudge that only says "a number was wrong" leaves
    /// the model to guess which, and it guesses the one it is most confident about — the one it invented.
    /// </summary>
    public static string NudgeFor(IReadOnlyList<string> figures) =>
        $"Your last reply reported {Describe(figures)}, which appear nowhere in the tool results you "
        + "were given this turn. You are reading them from memory rather than from the answer in "
        + "front of you. Write the reply again, copying every number straight out of the tool result "
        + "digit for digit; if the tool did not report a figure, do not state one.";

    private static string Describe(IReadOnlyList<string> figures) =>
        figures.Count == 1 ? $"the figure {figures[0]}" : "the figures " + string.Join(", ", figures);

    /// <summary>Whether <paramref name="reply"/> already carries the correction, which is never appended twice.</summary>
    public static bool CorrectionIsPresentIn(string? reply) =>
        reply is not null && reply.Contains(Correction, StringComparison.Ordinal);

    /// <summary>A maximal run of digits, bounded so it cannot match part of a longer number.</summary>
    [GeneratedRegex(@"(?<!\d)\d+(?!\d)")]
    private static partial Regex DigitRun();

    /// <summary>
    /// The substantial figures in <paramref name="reply"/> that appear nowhere in <paramref name="given"/>,
    /// in the order they are stated and without repeats. Empty when every figure is backed.
    /// </summary>
    /// <remarks>
    /// Separators are removed from both sides first, so a reply that writes <c>27,015</c> is backed by a
    /// tool that printed <c>27015</c>. Matching is on a maximal digit run at both ends: without that,
    /// <c>2701</c> would be found inside <c>27015</c> and a truncated figure would pass as measured.
    /// <para>
    /// <b>An empty <paramref name="given"/> flags nothing.</b> It means the turn recorded nothing, which is
    /// a fault in the record and not evidence that every figure was invented, and a check that fails
    /// closed there would contradict every correct answer on the way to reporting its own bug.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> UnbackedIn(string? reply, string? given)
    {
        if (string.IsNullOrWhiteSpace(reply) || string.IsNullOrWhiteSpace(given))
            return [];

        var backed = DigitRun().Matches(Strip(given)).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

        var unbacked = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var text = Strip(reply);

        foreach (Match match in DigitRun().Matches(text))
        {
            var figure = match.Value;
            if (figure.Length < SignificantDigits || backed.Contains(figure) || !seen.Add(figure))
                continue;

            if (IsDecade(text, match) && DecadeIsBacked(figure, backed))
                continue;

            unbacked.Add(figure);
        }

        return unbacked;
    }

    /// <summary>
    /// Whether the run names a decade: four digits ending in a zero, followed by <c>s</c> or <c>'s</c>
    /// ("the early 2000s", "the 1990's").
    /// </summary>
    private static bool IsDecade(string text, Match match)
    {
        if (match.Length != 4 || match.Value[3] != '0')
            return false;

        var after = match.Index + match.Length;
        if (after < text.Length && text[after] == 's')
            return after + 1 >= text.Length || !char.IsLetterOrDigit(text[after + 1]);

        return after + 1 < text.Length && text[after] is '\'' or '’' && text[after + 1] == 's'
            && (after + 2 >= text.Length || !char.IsLetterOrDigit(text[after + 2]));
    }

    /// <summary>
    /// A decade is backed by any backed year inside it. The reply derives the decade from a year it was
    /// given (a film from 2003 is "early 2000s"), so the decade's own digits never appear in a tool
    /// result; a decade with no backed year in it is still a figure from memory.
    /// </summary>
    private static bool DecadeIsBacked(string decade, HashSet<string> backed)
    {
        var start = int.Parse(decade, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var figure in backed)
        {
            if (figure.Length == 4
                && int.TryParse(figure, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year)
                && year >= start && year <= start + 9)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Removes the separators a figure is written with. Only characters INSIDE a number go — a decimal
    /// point stays, because <c>8.2</c> and <c>82</c> are different figures and joining them would make a
    /// fabricated one look backed.
    /// </summary>
    private static string Strip(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : SeparatorInsideNumber().Replace(text, string.Empty);

    [GeneratedRegex(@"(?<=\d)[,_ ](?=\d\d\d(?!\d))")]
    private static partial Regex SeparatorInsideNumber();
}
