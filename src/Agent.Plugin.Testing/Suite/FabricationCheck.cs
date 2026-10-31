using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>
/// The fabrication check, a universal check every plugin's suite can hold its replies to. Every number in
/// a reply must appear in something the model was given: a tool result, the context blocks of the turn, the
/// person's own words, or the arguments it sent (a window it chose is not a measurement it invented). A
/// figure the model derived, a count of the lines it was shown, is allowed when it equals a count of the
/// evidence. The check is textual and deterministic; what it flags is a figure with no source in the turn,
/// which is what a fabricated one is.
/// </summary>
public static partial class FabricationCheck
{
    [GeneratedRegex(@"\d+(?:[.,:]\d+)*")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"(?m)^\s*(?:[-*]\s+)?\d+[.)]\s")]
    private static partial Regex ListMarker();

    /// <summary>The check as a <see cref="SuiteSetup.UniversalChecks"/> entry, for a plugin whose turns carry no context blocks.</summary>
    public static IEnumerable<string> Universal(SuiteCase spec, TurnResult turn) => Check(turn);

    /// <summary>
    /// Every sentence that fails <paramref name="turn"/>. <paramref name="context"/> is the text of the context
    /// blocks the plugin sent with the turn, when the suite knows them.
    /// </summary>
    public static IEnumerable<string> Check(TurnResult turn, string context = "")
    {
        var corpus = Corpus(turn, context);
        HashSet<string> known = [.. Numbers(corpus)];
        HashSet<int> counts = [.. LineCounts(turn, context)];

        // A tool that says nobody, none or nothing measured an empty count: "0" is its figure in digits.
        if (NothingRegex().IsMatch(corpus))
            known.Add("0");

        var reply = ListMarker().Replace(turn.Said, "");
        var unsourced = new List<string>();
        foreach (var number in Numbers(reply).Distinct())
        {
            if (known.Contains(number))
                continue;
            if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && counts.Contains(n))
                continue;
            if (Contained(corpus, number))
                continue;
            unsourced.Add(number);
        }

        if (unsourced.Count > 0)
            yield return $"figures in the reply that no tool result, context block or message holds: {string.Join(", ", unsourced)}";
    }

    [GeneratedRegex(@"(?i)\b(nobody|no one|none|nothing|no [a-z]+s)\b")]
    private static partial Regex NothingRegex();

    private static string Corpus(TurnResult turn, string context) =>
        string.Join('\n',
            [context, turn.Prompt, .. turn.Calls.Select(c => c.Summary), .. turn.Calls.Select(c => c.Arguments?.ToJsonString() ?? "")]);

    private static IEnumerable<int> LineCounts(TurnResult turn, string context)
    {
        foreach (var text in turn.Calls.Select(c => c.Summary).Append(context))
        {
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            yield return lines;
            yield return lines - 1;
        }

        // The context's own lists are counted by what they hold.
        foreach (var block in context.Split("</context>", StringSplitOptions.RemoveEmptyEntries))
            yield return block.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>The numbers a text writes, each as its digits without leading zeros, a dotted or timed token also as its parts.</summary>
    public static IEnumerable<string> Numbers(string text)
    {
        foreach (Match m in NumberRegex().Matches(text))
        {
            var value = m.Value.Replace(',', '.');
            var parts = value.Split(['.', ':'], StringSplitOptions.RemoveEmptyEntries);
            yield return Normalise(value);
            if (parts.Length > 1)
                foreach (var part in parts)
                    yield return Normalise(part);
        }
    }

    private static string Normalise(string token)
    {
        if (token.Contains('.') && decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && token.Count(c => c == '.') == 1)
            return d.ToString("0.#########", CultureInfo.InvariantCulture);

        var trimmed = token.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>"1.21" is held by "1.21.4": the number appears in the corpus at a token boundary.</summary>
    private static bool Contained(string corpus, string number) =>
        Regex.IsMatch(corpus, @"(?<![\d.])0*" + Regex.Escape(number) + @"(?!\d)");
}
