using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that names something the turn was never given: a film from the model's memory, a
/// server that does not exist.
/// </summary>
/// <remarks>
/// <para>
/// The plugin supplies the shape of a claim (<see cref="ClaimPattern"/>, a regular expression and the
/// capture that is the claim); the harness owns the comparison. Every capture in the reply must appear in
/// what the pattern is held to, compared as letters and digits only, lowercased and without accents, so
/// <c>Glass Anthem</c> is backed by <c>glass-anthem</c> in a tool's answer and <c>Amelie</c> by
/// <c>Amélie</c>. What the person wrote this turn and what the conversation already said back a claim
/// too: repeating a name is not inventing one.
/// </para>
/// <para>
/// <b>It fails open.</b> A pattern that runs out of time on a reply is not evidence of a fault, so the
/// reply stands unchecked by that pattern, and registration refuses a pattern that backtracks on a probe.
/// </para>
/// </remarks>
public sealed class UnsupportedClaim
{
    /// <summary>The most a pattern may spend on one reply.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>The most matches of one pattern examined in one reply.</summary>
    public const int MaxMatches = 64;

    /// <summary>The harness's sentence when the pattern gives none.</summary>
    public const string DefaultAdvice = "Name only what a tool returned, or say you could not find it.";

    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex> Compiled = new();

    private readonly Regex _regex;
    private readonly int _group;

    public UnsupportedClaim(ClaimPattern pattern)
    {
        Pattern = pattern;
        _regex = Compile(pattern.Pattern, pattern.CaseInsensitive);
        _group = GroupOf(_regex, pattern.Group) ?? 0;
        AgainstContext = pattern.Against == ClaimSources.ToolResultsAndContext;
    }

    public ClaimPattern Pattern { get; }

    /// <summary>Whether the context blocks back a claim as well as the tool results.</summary>
    public bool AgainstContext { get; }

    /// <summary>The regular expression of a claim, with the timeout every use runs under.</summary>
    public static Regex Compile(string pattern, bool ignoreCase) =>
        Compiled.GetOrAdd((pattern, ignoreCase), key => new Regex(
            key.Pattern,
            RegexOptions.CultureInvariant | (key.IgnoreCase ? RegexOptions.IgnoreCase : 0),
            MatchTimeout));

    /// <summary>The number of the group <paramref name="name"/> names (a name or a number); null when the pattern has none.</summary>
    public static int? GroupOf(Regex regex, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;

        var byName = regex.GroupNumberFromName(name.Trim());
        if (byName >= 0)
            return byName;

        return int.TryParse(name.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
               && regex.GetGroupNumbers().Contains(number)
            ? number
            : null;
    }

    /// <summary>
    /// The claims in <paramref name="reply"/> that nothing backs, each as it is written in the reply,
    /// in order and without repeats. Empty when every claim is backed, when the reply makes none, or
    /// when the pattern ran out of time.
    /// </summary>
    /// <param name="reply">The reply under review.</param>
    /// <param name="backing">Everything that backs a claim: the tool results, and the context when the pattern is held to it.</param>
    public IReadOnlyList<string> UnsupportedIn(string? reply, string backing)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return [];

        var haystack = Normalise(backing);
        var unsupported = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var examined = 0;
            foreach (Match match in _regex.Matches(reply))
            {
                if (++examined > MaxMatches)
                    break;

                var claim = match.Groups[_group];
                if (!claim.Success)
                    continue;

                var key = Normalise(claim.Value);
                if (key.Length == 0 || haystack.Contains(key, StringComparison.Ordinal) || !seen.Add(key))
                    continue;

                // Shown from the claim to the end of the match: the claim with what the pattern ties to
                // it ("Glass Anthem (2024)"), without the list marker or the words before it.
                unsupported.Add(match.Value[(claim.Index - match.Index)..].Trim());
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }

        return unsupported;
    }

    /// <summary>
    /// Letters and digits only, lowercased, without accents: the form two spellings of one name share.
    /// </summary>
    public static string Normalise(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (LatinFold.Of(c) is { } folded)
                builder.Append(folded);
            else if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>The model-facing half: names the unsupported claims and says what to do instead.</summary>
    public string NudgeFor(IReadOnlyList<string> claims) =>
        (AgainstContext ? "Neither a tool nor the context you were given contained: " : "No tool returned: ")
        + string.Join("; ", claims) + ". "
        + (string.IsNullOrWhiteSpace(Pattern.Advice) ? DefaultAdvice : Pattern.Advice.Trim())
        + " Write the reply again.";

    /// <summary>Shown after the reply already on screen, so the attempt that follows reads as a second one.</summary>
    public const string RetryNotice =
        "\n\n*(Correction — that reply named something no tool returned. Checking again.)*\n\n";

    /// <summary>Appended when the claims are still unsupported after the second attempt.</summary>
    public static string CorrectionFor(IReadOnlyList<string> claims) =>
        "\n\n**Correction — not from any tool result in this turn: " + string.Join("; ", claims)
        + ".** Treat those as unverified.";
}
