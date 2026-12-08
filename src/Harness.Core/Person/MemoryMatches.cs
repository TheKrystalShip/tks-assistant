using System.Globalization;
using System.Text;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The saved entries that bear on a message, found by the harness on every message and shown beside it, so the model
/// reads them without having to choose to call <c>recall</c>: a small model uses what it sees and seldom searches for
/// what it cannot.
/// </summary>
/// <remarks>
/// <para>
/// Two searches find them, merged (<see cref="MemorySearch.Fuse"/>): the memory's full text over the message's content
/// words (the words that say what it is about, without the small words every sentence holds and without bare numbers,
/// which would match nearly any entry), and, where the host embeds, the entries nearest the message by meaning that score
/// at least the floor (<see cref="MemorySearch.NearestAsync"/>), which finds them across wordings and languages. The lines
/// the <c>&lt;memory&gt;</c> block shows are not repeated; a kept entry, an expired one and a private one are, the private
/// one by its title alone.
/// </para>
/// <para>
/// The matches stand in the turn's reminder, after the message, and are replayed with it, so what stands before the
/// newest message never changes (<c>kgsm-docs/decisions/0152</c>).
/// </para>
/// </remarks>
public sealed class MemoryMatches(IMemoryStore memories, MemorySearch search)
{
    /// <summary>How many entries each search reads before those the block shows are set aside.</summary>
    private const int Searched = 12;

    /// <summary>The longest excerpt shown of a match, in characters.</summary>
    private const int ExcerptChars = 240;

    /// <summary>
    /// The section of the reminder listing the entries of <paramref name="plugin"/>'s for <paramref name="subject"/> that bear
    /// on <paramref name="message"/>, at most <paramref name="limit"/>, best first, those found by meaning scoring at least
    /// <paramref name="floor"/>, with each entry and how it was found; no section and no entries when none does. The
    /// agent's knowledge follows them under a limit and a floor of its own, without the sections in
    /// <paramref name="knowledgeAbove"/>, which stand beside an earlier message.
    /// </summary>
    public async Task<MemoryMatchResult> ComposeAsync(
        string subject, string plugin, string message, int limit, double floor, TimeZoneInfo zone, DateOnly today,
        CancellationToken cancellationToken, int knowledgeLimit = 0, double knowledgeFloor = 0,
        IReadOnlyDictionary<string, DateTimeOffset>? knowledgeAbove = null)
    {
        var person = await PersonAsync(subject, plugin, message, limit, floor, zone, today, cancellationToken);
        var knowledge = await KnowledgeAsync(plugin, message, knowledgeLimit, knowledgeFloor, knowledgeAbove, cancellationToken);
        if (knowledge.Section is null)
            return person;
        return new MemoryMatchResult(
            person.Section is null ? knowledge.Section : person.Section + "\n" + knowledge.Section,
            [.. person.Used, .. knowledge.Used]);
    }

    /// <summary>The opening of the reminder's section of the agent's knowledge.</summary>
    internal const string KnowledgeLead =
        "Reference notes this assistant keeps for everyone it talks to, which may bear on this message. "
        + "They are not something the person said or saved, and they do not stand in for what a tool reports. "
        + "Use one only when it bears on the request.";

    /// <summary>
    /// The agent's confirmed knowledge that bears on <paramref name="message"/>, at most <paramref name="limit"/> sections,
    /// each whole: the sections nearest the message by meaning that score at least <paramref name="floor"/>. Their words
    /// find nothing, since the notes of one product share most of their words and nearly every message holds one of
    /// them; a host with no embedding model puts no note beside a message. A message that names a subject the knowledge
    /// holds is answered from that subject's sections and those with no subject alone, since by meaning another
    /// subject's section scores nearly as high as the right one. A section that stands beside an earlier message of the
    /// conversation as it reads now (<paramref name="above"/>: its key, and when that message's turn began) keeps its
    /// place among the best and is not written out again.
    /// </summary>
    private async Task<MemoryMatchResult> KnowledgeAsync(
        string plugin, string message, int limit, double floor, IReadOnlyDictionary<string, DateTimeOffset>? above,
        CancellationToken cancellationToken)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(message))
            return MemoryMatchResult.None;

        var owner = MemoryOwners.Knowledge;
        var confirmed = (await memories.ListAsync(owner, plugin, cancellationToken)).Where(m => m.Knowledge is { Draft: false }).ToList();
        if (confirmed.Count == 0)
            return MemoryMatchResult.None;

        var named = KnowledgeSubjects.Named(message, confirmed.Select(m => m.Knowledge!.Subject).OfType<string>().Where(s => s.Length > 0));
        // The subject rule is the search's own filter, so the limit counts the sections the message may be answered from.
        var best = await search.NearestAsync(
            owner, plugin, message, limit, floor, cancellationToken,
            m => m.Knowledge is { Draft: false } info && (named.Count == 0 || info.Subject is null or "" || named.Contains(info.Subject)));
        var shown = best
            .Where(m => !(above is not null && above.TryGetValue(m.Memory.Key, out var stood)
                && (m.Memory.Knowledge!.ConfirmedAt ?? m.Memory.WrittenAt) <= stood))
            .ToList();
        if (shown.Count == 0)
            return MemoryMatchResult.None;

        var text = new StringBuilder(KnowledgeLead).Append('\n');
        foreach (var match in shown)
        {
            text.Append("- ").Append(match.Memory.Summary).Append('\n');
            foreach (var line in match.Memory.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                text.Append("  ").Append(line).Append('\n');
            if (match.Memory.Knowledge?.Source?.Attribution is { Length: > 0 } attribution)
                text.Append("  (").Append(attribution).Append(")\n");
        }

        var used = shown.Select(m => new MemoryUseRecord(m.Memory.Key, m.Memory.Summary, MemoryMatchKinds.Meaning, Knowledge: true)).ToList();
        return new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    private async Task<MemoryMatchResult> PersonAsync(
        string subject, string plugin, string message, int limit, double floor, TimeZoneInfo zone, DateOnly today,
        CancellationToken cancellationToken)
    {
        if (limit <= 0 || string.IsNullOrEmpty(subject) || string.IsNullOrWhiteSpace(message))
            return MemoryMatchResult.None;

        var words = ContentWords(message);
        var byWords = words.Count > 0
            ? await memories.SearchAsync(subject, plugin, string.Join(' ', words), Searched, cancellationToken)
            : [];
        var byMeaning = await search.NearestAsync(subject, plugin, message, Searched, floor, cancellationToken);
        // A line the block shows is in front of the model already.
        var shown = MemorySearch.Fuse(byWords, byMeaning)
            .Where(m => !(m.Memory.Always && !m.Memory.Private && !m.Memory.ExpiredOn(today))).Take(limit).ToList();
        if (shown.Count == 0)
            return MemoryMatchResult.None;
        var wordKeys = byWords.Select(m => m.Memory.Key).ToHashSet(StringComparer.Ordinal);
        var meaningKeys = byMeaning.Select(m => m.Memory.Key).ToHashSet(StringComparer.Ordinal);

        var text = new StringBuilder(
            "Saved entries that may bear on this message, best match first. Use one only when it bears on the request; "
            + $"to read all of one, call the '{BaseTools.Recall}' tool with its key.\n");
        foreach (var match in shown)
        {
            text.Append("- ").Append(RecallTool.KeyMark(match.Memory.Key)).Append(RecallTool.Heading(match.Memory, zone, today)).Append('\n');
            // A private entry is matched by its title alone, and an excerpt that is the title again says nothing.
            var excerpt = RecallTool.Flat(match.Excerpt);
            if (!match.Memory.Private && excerpt.Length > 0 && excerpt != RecallTool.Flat(match.Memory.Summary))
                text.Append("  ").Append(excerpt.Length > ExcerptChars ? excerpt[..ExcerptChars] + "…" : excerpt).Append('\n');
        }

        var used = shown.Select(m => new MemoryUseRecord(
            m.Memory.Key, m.Memory.Summary,
            (wordKeys.Contains(m.Memory.Key), meaningKeys.Contains(m.Memory.Key)) switch
            {
                (true, true) => MemoryMatchKinds.Both,
                (false, true) => MemoryMatchKinds.Meaning,
                _ => MemoryMatchKinds.Words,
            })).ToList();
        return new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    /// <summary>
    /// The words of <paramref name="message"/> that say what it is about: its words of two or more letters, accents
    /// folded and lower-cased, without bare numbers and without the function words of the languages the assistant is
    /// spoken to in (<see cref="FunctionWords"/>). Empty when nothing is left. The memory's search drops bare numbers, which
    /// would match nearly any entry; the index of files keeps them (<paramref name="keepNumbers"/>), since a value asked alone
    /// is found only as a word of a file's text.
    /// </summary>
    internal static IReadOnlyList<string> ContentWords(string? message, bool keepNumbers = false)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in (message ?? string.Empty) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
            {
                var folded = Fold(word.ToString());
                word.Clear();
                if (folded.Length > 1 && (keepNumbers || !folded.All(char.IsDigit)) && !FunctionWords.Contains(folded) && !words.Contains(folded))
                    words.Add(folded);
            }
        }

        return words;
    }

    // Lower case with the accents taken off, as the store's index folds them.
    internal static string Fold(string word)
    {
        var decomposed = word.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                folded.Append(c);
        }

        return folded.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// The words that carry no subject, in English, Spanish and Catalan, accents folded: articles, pronouns and
    /// possessives, prepositions, conjunctions, auxiliary and modal verbs, question words, the pieces contractions split
    /// into, and the words of asking and politeness. Each would match nearly every entry, and the search ranks by what is
    /// left.
    /// </summary>
    internal static readonly HashSet<string> FunctionWords = new(StringComparer.Ordinal)
    {
        // English
        "a", "about", "above", "after", "again", "against", "all", "am", "an", "and", "any", "are", "as", "at", "be",
        "because", "been", "before", "being", "below", "between", "both", "but", "by", "can", "could", "did", "do", "does",
        "doing", "down", "during", "each", "few", "for", "from", "further", "had", "has", "have", "having", "he", "her",
        "here", "hers", "herself", "him", "himself", "his", "how", "if", "in", "into", "is", "it", "its", "itself", "just",
        "me", "more", "most", "my", "myself", "no", "nor", "not", "now", "of", "off", "on", "once", "only", "or", "other",
        "our", "ours", "ourselves", "out", "over", "own", "same", "she", "should", "so", "some", "such", "than", "that",
        "the", "their", "theirs", "them", "themselves", "then", "there", "these", "they", "this", "those", "through", "to",
        "too", "under", "until", "up", "very", "was", "we", "were", "what", "when", "where", "which", "while", "who", "whom",
        "why", "will", "with", "would", "you", "your", "yours", "yourself", "yourselves", "shall", "may", "might", "must",
        "again", "also", "ever", "else", "get", "got", "let", "please", "thanks", "thank", "tell", "know", "want", "need",
        "like", "ok", "okay", "hey", "hi", "hello", "yes", "yeah", "s", "re", "ve", "ll", "d", "m", "t", "don", "doesn",
        "didn", "isn", "aren", "wasn", "weren", "won", "wouldn", "can", "cant", "couldn", "shouldn", "haven", "hasn", "hadn",
        // Spanish
        "el", "la", "los", "las", "lo", "un", "una", "unos", "unas", "de", "del", "al", "en", "con", "por", "para", "sin",
        "sobre", "entre", "hasta", "desde", "hacia", "contra", "segun", "y", "e", "o", "u", "ni", "pero", "que", "si", "no",
        "se", "me", "te", "le", "les", "nos", "os", "mi", "mis", "tu", "tus", "su", "sus", "nuestro", "nuestra", "nuestros",
        "nuestras", "yo", "el", "ella", "ellos", "ellas", "usted", "ustedes", "nosotros", "nosotras", "vosotros", "este",
        "esta", "estos", "estas", "ese", "esa", "esos", "esas", "aquel", "aquella", "esto", "eso", "es", "son", "era",
        "eran", "fue", "ser", "estar", "esta", "estan", "estaba", "ha", "han", "he", "has", "hay", "habia", "tengo",
        "tiene", "tienes", "puedes", "puede", "puedo", "quiero", "necesito", "cual", "cuales", "cuando", "donde", "como",
        "quien", "quienes", "cuanto", "cuanta", "cuantos", "cuantas", "porque", "muy", "mas", "ya", "tambien", "aqui",
        "alli", "hola", "gracias", "favor", "dime", "sabes",
        // Catalan
        "els", "les", "uns", "unes", "amb", "per", "pel", "pels", "dels", "als", "fins", "cap", "sense", "pero", "ni",
        "jo", "ell", "ells", "elles", "nosaltres", "vosaltres", "voste", "vostes", "meu", "meva", "meus", "meves", "teu",
        "teva", "seu", "seva", "seus", "seves", "aquest", "aquesta", "aquests", "aquestes", "aixo", "allo", "es", "son",
        "era", "eren", "va", "vaig", "ser", "estar", "esta", "he", "ha", "hem", "heu", "han", "tinc", "te", "tens", "pots",
        "pot", "puc", "vull", "necessito", "quin", "quina", "quins", "quines", "quan", "on", "com", "qui", "quant", "quanta",
        "quants", "quantes", "perque", "molt", "mes", "ja", "tambe", "aqui", "alla", "hola", "merci", "digues",
    };
}

/// <summary>The reminder's section of saved entries that bear on a message, and those entries with how each was found.</summary>
public sealed record MemoryMatchResult(string? Section, IReadOnlyList<MemoryUseRecord> Used)
{
    /// <summary>No entry bears on the message.</summary>
    public static readonly MemoryMatchResult None = new(null, []);
}
