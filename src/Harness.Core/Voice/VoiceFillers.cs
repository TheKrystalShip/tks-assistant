namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// The sounds a person makes while thinking, as a recogniser writes them, per language: an utterance made only of these
/// holds no request, so it is held until words come or the client settles it. The languages are the common command set's,
/// and Dutch and German, which Galley's commands use. Words are as <see cref="VoiceText.Words"/> folds them.
/// </summary>
internal static class VoiceFillers
{
    private static readonly Dictionary<string, HashSet<string>> ByLanguage = new(StringComparer.Ordinal)
    {
        ["en"] = ["um", "umm", "uh", "uhh", "uhm", "er", "erm", "ah", "eh", "hm", "hmm", "mm", "mmm", "mhm"],
        ["es"] = ["eh", "ehh", "em", "ehm", "ah", "este", "pues", "hm", "hmm", "mm", "mmm"],
        ["ca"] = ["eh", "ehh", "em", "ehm", "ah", "doncs", "hm", "hmm", "mm", "mmm"],
        ["nl"] = ["eh", "ehm", "euh", "uh", "uhm", "ah", "hm", "hmm", "mm", "mmm"],

        // Folded: "äh" is "ah", "ähm" is "ahm", "öh" is "oh".
        ["de"] = ["ah", "ahm", "oh", "eh", "ehm", "hm", "hmm", "mm", "mmm"],
    };

    private static readonly HashSet<string> All = [.. ByLanguage.Values.SelectMany(v => v)];

    /// <summary>The languages the fillers are kept for.</summary>
    public static IReadOnlyCollection<string> Languages => ByLanguage.Keys;

    /// <summary>The fillers of <paramref name="language"/>; empty for a language with none.</summary>
    public static IReadOnlySet<string> Of(string language) => ByLanguage.GetValueOrDefault(language) ?? [];

    /// <summary>
    /// Whether <paramref name="text"/> has words and every one is a filler of some language: "um", "Hmm.", "uh, um". The
    /// recogniser's blank (<c>[BLANK_AUDIO]</c>) is no words at all and is <see cref="VoiceText.IsBlank"/>'s.
    /// </summary>
    public static bool IsOnlyFillers(string? text)
    {
        if (VoiceText.IsBlank(text))
            return false;

        var words = VoiceText.Words(text);
        return words.Count > 0 && words.All(All.Contains);
    }
}
