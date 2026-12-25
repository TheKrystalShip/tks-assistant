using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// Reads LiteRT-LM's refusal of a request larger than its window out of the words it fails with; it gives no code of its own.
/// Opening a conversation fails as "Exceeding the maximum number of tokens allowed: 8350 &gt;= 8192", and a message sent to an
/// open one as "Prefill input length exceeds available state entries (remaining capacity: 366)".
/// </summary>
internal static partial class LiteRtLmRefusal
{
    /// <summary>The refusal, with the figures where the engine gives them; null when it failed for something else.</summary>
    public static ContextExceededException? Read(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        if (Opening().Match(message) is { Success: true } sizes)
            return new ContextExceededException(Tokens(sizes.Groups["prompt"]), Tokens(sizes.Groups["window"]));

        return message.Contains("ContextLimitReached", StringComparison.Ordinal)
               || message.Contains("exceeds available state entries", StringComparison.OrdinalIgnoreCase)
            ? new ContextExceededException()
            : null;
    }

    private static int? Tokens(Group figure) =>
        int.TryParse(figure.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) ? tokens : null;

    [GeneratedRegex(@"maximum number of tokens allowed: (?<prompt>\d+) >= (?<window>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Opening();
}
