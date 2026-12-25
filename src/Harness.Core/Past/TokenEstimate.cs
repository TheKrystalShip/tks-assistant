namespace TheKrystalShip.Harness.Past;

/// <summary>
/// What a text costs a model, in tokens, without a tokenizer to ask. Prose in Latin letters runs to more than four characters a token, and
/// a table or a list of numbers to little more than one, so each character counts by its kind. For prose the sum is somewhat more than
/// Gemma's tokenizer makes of it, for tables, numbers and code close to that, and for a long run of random letters about half.
/// </summary>
internal static class TokenEstimate
{
    public static int Of(string text)
    {
        var sum = 0.0;
        foreach (var c in text)
            sum += Of(c);
        return (int)Math.Ceiling(sum);
    }

    /// <summary>How many of a text's first characters <paramref name="tokens"/> hold.</summary>
    public static int CharactersWithin(string text, int tokens)
    {
        var left = (double)tokens;
        for (var i = 0; i < text.Length; i++)
            if ((left -= Of(text[i])) < 0)
                return i;
        return text.Length;
    }

    private static double Of(char c) => c switch
    {
        ' ' or (>= 'a' and <= 'z') => 0.25,
        >= 'A' and <= 'Z' => 0.5,
        // Digits, punctuation, symbols and line ends.
        < '\u00c0' => 1,
        // Latin letters with marks; Greek, Cyrillic, Hebrew and Arabic.
        < '\u0700' => 0.5,
        _ => 0.75,
    };
}
