using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// Reads LiteRT-LM's refusal of a request larger than its window out of the words it fails with; it gives no code of its own.
/// A text that is too long by itself fails as "Exceeding the maximum number of tokens allowed: 8350 &gt;= 8192", which counts that
/// text and not what the conversation holds before it, and a message sent to an open conversation as "Not enough space left in
/// the context window for the input: 8034 tokens in the context + 356 input tokens &gt;= 8192". Which words come depends on where
/// in the engine the window ends, so every sentence its library holds for that is one here.
/// </summary>
internal static partial class LiteRtLmRefusal
{
    /// <summary>The refusal, with the figures where the engine gives them; null when it failed for something else.</summary>
    public static ContextExceededException? Read(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        if (Whole().Match(message) is { Success: true } whole)
            return new ContextExceededException(contextWindow: Tokens(whole.Groups["window"]));
        if (Sent().Match(message) is { Success: true } sent)
            return new ContextExceededException(Tokens(sent.Groups["held"]) + Tokens(sent.Groups["input"]), Tokens(sent.Groups["window"]));

        return Full().IsMatch(message) ? new ContextExceededException() : null;
    }

    private static int? Tokens(Group figure) =>
        int.TryParse(figure.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) ? tokens : null;

    [GeneratedRegex(@"maximum number of tokens allowed: \d+ >= (?<window>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Whole();

    [GeneratedRegex(@"(?<held>\d+) tokens in the context \+ (?<input>\d+) input tokens >= (?<window>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Sent();

    [GeneratedRegex(
        @"ContextLimitReached|context window|number of tokens reached|token ids are too long|exceeds available state entries"
        + @"|exceeds (the KV cache size|cache capacity|max_num_tokens|max sequence length)|kv-cache (size reached|update out of range)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Full();
}
