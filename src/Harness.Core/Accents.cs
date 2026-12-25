using System.Text;

namespace TheKrystalShip.Harness;

/// <summary>
/// Letters without their accents, for words compared however a person writes them. It is a table, since the harness is built without culture
/// data, where <see cref="string.Normalize()"/> takes no accent apart and reports nothing.
/// </summary>
internal static class Accents
{
    private const string With = "àáâãäåāăąçćĉċčďèéêëēĕėęěĝğġģĥìíîïĩīĭįĵķĺļľñńņňòóôõöōŏőŕŗřśŝşšţťùúûüũūŭůűųŵýÿŷźżž";
    private const string Without = "aaaaaaaaacccccdeeeeeeeeegggghiiiiiiiijklllnnnnoooooooorrrssssttuuuuuuuuuuwyyyzzz";

    /// <summary><paramref name="letter"/> in lower case, without its accent.</summary>
    public static char Fold(char letter)
    {
        letter = char.ToLowerInvariant(letter);
        return letter < 'à' || With.IndexOf(letter) is not (>= 0 and var at) ? letter : Without[at];
    }

    /// <summary><paramref name="text"/> in lower case, without its accents, those written as marks of their own among them.</summary>
    public static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        foreach (var letter in text)
            if (letter is not (>= '̀' and <= 'ͯ'))
                folded.Append(Fold(letter));
        return folded.ToString();
    }
}
