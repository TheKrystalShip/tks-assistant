using System.Globalization;
using System.Text;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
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
/// tks-embedding's search beside a message finds them (<see cref="MemorySearch"/>): the memory's words over the message's
/// content words, and, where the host embeds, the entries nearest the message by meaning over the model's floor, which
/// finds them across wordings and languages, merged. The lines the <c>&lt;memory&gt;</c> block shows are set aside before
/// the limit; a kept entry, an expired one and a private one are not, the private one shown by its title alone.
/// </para>
/// <para>
/// A follow-up ("and the phone number?") says too little of what it is about, and alone finds nothing or an entry like it by chance. A
/// message of at most <see cref="FollowUpWords"/> content words is searched once more, read together with the person's message before it,
/// by meaning alone. The nearest entry comes first, with the whole passage that fits the two: beside the message before it only a part
/// was shown, chosen for that message's own words.
/// </para>
/// <para>
/// The matches stand in the turn's reminder, after the message, and are replayed with it, so what stands before the
/// newest message never changes (<c>kgsm-docs/decisions/0152</c>).
/// </para>
/// </remarks>
public sealed class MemoryMatches(
    IMemoryStore memories, MemorySearch search, EmbeddingEngine engine, AgentKnowledge knowledge, ILogger<MemoryMatches> logger)
{
    /// <summary>
    /// The most content words a follow-up holds. Measured on tks-embedding's set of follow-ups (<c>tools/floors/follow-ups.json</c>): a
    /// third answers one more of its 63 and has more than twice as many messages about something else read the last subject again.
    /// </summary>
    internal const int FollowUpWords = 2;

    /// <summary>
    /// The section of the reminder listing the entries of <paramref name="plugin"/>'s for <paramref name="subject"/> that bear
    /// on <paramref name="message"/>, at most <paramref name="limit"/>, best first, with each entry and how it was found; no
    /// section and no entries when none does. The agent's knowledge follows them under a limit of its own, without the
    /// sections in <paramref name="knowledgeAbove"/>, which stand beside an earlier message, placed by the agent's
    /// <paramref name="cut"/> when it gives one. An agent without <paramref name="memory"/> gets its knowledge alone. A message
    /// that follows up on <paramref name="before"/> is searched together with it; null: no message is. A search that goes wrong finds
    /// nothing: the message is answered without it.
    /// </summary>
    public async Task<MemoryMatchResult> ComposeAsync(
        string subject, string plugin, string message, int limit, TimeZoneInfo zone, DateOnly today,
        CancellationToken cancellationToken, int knowledgeLimit = 0,
        IReadOnlyDictionary<string, DateTimeOffset>? knowledgeAbove = null, ProfileKnowledge? cut = null, bool memory = true,
        EarlierMessage? before = null)
    {
        var person = memory
            ? await FoundAsync("saved entries", plugin, () => PersonAsync(subject, plugin, message, before, limit, zone, today, cancellationToken), cancellationToken)
            : MemoryMatchResult.None;
        var known = await FoundAsync(
            "knowledge", plugin, () => KnowledgeAsync(plugin, message, knowledgeLimit, knowledgeAbove, cut, cancellationToken), cancellationToken);
        if (known.Section is null)
            return person;
        return new MemoryMatchResult(
            person.Section is null ? known.Section : person.Section + "\n" + known.Section,
            [.. person.Used, .. known.Used]);
    }

    private async Task<MemoryMatchResult> FoundAsync(
        string what, string plugin, Func<Task<MemoryMatchResult>> find, CancellationToken cancellationToken)
    {
        try
        {
            return await find();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The {What} of {Agent} could not be searched beside a message", what, plugin);
            return MemoryMatchResult.None;
        }
    }

    /// <summary>The opening of the reminder's section of the agent's knowledge.</summary>
    internal const string KnowledgeLead =
        "Reference notes this assistant keeps for everyone it talks to, which may bear on this message. "
        + "They are not something the person said or saved, and they do not stand in for what a tool reports. "
        + "Use one only when it bears on the request.";

    /// <summary>
    /// The agent's knowledge that bears on <paramref name="message"/>: the passages of its documents nearest the message by
    /// meaning over the floors of the model, at most <paramref name="limit"/>, each whole with its credit line, narrowed to
    /// the subjects the message names and the documents of none, and a line for each picture, video or other file found
    /// (its path, kind, day, place and what it is, which <c>read</c> opens). Words find passages of none: the documents of
    /// one product share most of their words. A host with no embedding model, or a model with no measured floor, puts no
    /// passage beside a message. What stands beside an earlier message of the conversation as it reads now
    /// (<paramref name="above"/>, by the engine's key) keeps its place among the best and is not written out again. An
    /// agent's <paramref name="cut"/> places documents instead of passages: the most it names, each once, whole or as its best
    /// passage, the first passage of each document their text links to, within its budget, over its floors (the engine's
    /// rules); the file lines stay at most <paramref name="limit"/>.
    /// </summary>
    private async Task<MemoryMatchResult> KnowledgeAsync(
        string plugin, string message, int limit, IReadOnlyDictionary<string, DateTimeOffset>? above, ProfileKnowledge? cut,
        CancellationToken cancellationToken)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(message))
            return MemoryMatchResult.None;

        await knowledge.FolderAsync(plugin, cancellationToken);
        var found = await engine.SearchKnowledgeAsync(KnowledgeRequest(plugin, message, limit, above, cut), cancellationToken);
        if (found.Passages.Count == 0 && found.Files.Count == 0)
            return MemoryMatchResult.None;

        var text = new StringBuilder();
        var used = new List<MemoryUseRecord>();
        if (found.Passages.Count > 0)
        {
            text.Append(KnowledgeLead).Append('\n');
            foreach (var hit in found.Passages)
            {
                text.Append("- ").Append(hit.Title).Append(" (").Append(knowledge.DisplayPath(plugin, hit.Collection, hit.Path)).Append(")\n");
                // A whole document ends on a line break, which would stand as a blank line of its own.
                var body = hit.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
                foreach (var line in (hit.Whole ? body.TrimEnd('\n') : body).Split('\n'))
                    text.Append("  ").Append(line).Append('\n');
                if (hit.Attribution?.Credit is { Length: > 0 } credit)
                    text.Append("  (").Append(credit).Append(")\n");
                used.Add(new MemoryUseRecord(
                    hit.Key, hit.Title, hit.Found == KnowledgeFound.Link ? MemoryMatchKinds.Link : MemoryMatchKinds.Meaning, Knowledge: true));
            }
        }

        if (found.Files.Count > 0)
        {
            text.Append(FilesLead).Append('\n');
            foreach (var hit in found.Files)
            {
                var path = knowledge.DisplayPath(plugin, hit.Collection, hit.Path);
                text.Append("- ").Append(path).Append(", ").Append(hit.Kind);
                if (hit.Day is { } day)
                    text.Append(", ").Append(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (hit.Place is { Length: > 0 } place)
                    text.Append(", ").Append(place);
                if (hit.What is { Length: > 0 } what)
                    text.Append(": ").Append(what);
                text.Append('\n');
                used.Add(new MemoryUseRecord(
                    hit.Key, path,
                    hit.Found switch { Provenance.Both => MemoryMatchKinds.Both, Provenance.Words => MemoryMatchKinds.Words, _ => MemoryMatchKinds.Meaning },
                    Knowledge: true));
            }
        }

        return new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    /// <summary>
    /// The engine's search beside <paramref name="message"/> for <paramref name="plugin"/>'s knowledge: at most
    /// <paramref name="limit"/> passages, without the sections the conversation still replays (<paramref name="above"/>);
    /// with the agent's <paramref name="cut"/>, its documents as the cut places them and at most <paramref name="limit"/>
    /// file lines.
    /// </summary>
    internal static KnowledgeSearchRequest KnowledgeRequest(
        string plugin, string message, int limit, IReadOnlyDictionary<string, DateTimeOffset>? above, ProfileKnowledge? cut = null) =>
        cut?.Documents is not { } documents
            ? new(plugin, message, limit) { Replayed = [.. above?.Keys ?? []] }
            : new(plugin, message, limit)
            {
                Replayed = [.. above?.Keys ?? []],
                // With a cut the limit counts no passages, so the file lines are held to it by name.
                FileLimit = limit,
                Cut = new KnowledgeCut(
                    documents, cut.Whole == true, cut.Links == true, cut.Budget,
                    [.. (cut.Floors ?? []).Select(f => new KnowledgeFloor(f.Collection, f.Model, f.Width ?? 0, f.Floor ?? 0))]),
            };

    /// <summary>The opening of the lines for files of the agent's knowledge.</summary>
    internal const string FilesLead = "Files of this assistant's knowledge that may bear on this message; open one with the read tool.";

    private async Task<MemoryMatchResult> PersonAsync(
        string subject, string plugin, string message, EarlierMessage? before, int limit, TimeZoneInfo zone, DateOnly today,
        CancellationToken cancellationToken)
    {
        if (limit <= 0 || string.IsNullOrEmpty(subject) || string.IsNullOrWhiteSpace(message))
            return MemoryMatchResult.None;

        // A line the block shows is in front of the model already.
        var block = (await memories.ListAsync(subject, plugin, cancellationToken))
            .Where(m => m.Always && !m.Private && !m.ExpiredOn(today)).Select(m => m.Key).ToList();
        var shown = await search.FindAsync(
            new MemoryFind(subject, plugin, message, MemorySearchCallers.Message, limit) { Shown = block }, cancellationToken);
        // Whatever so short a message found alone, by a word or by its meaning, says little of what it is about.
        var followed = before is not null && MayFollowUp(message)
            ? await FollowedAsync(subject, plugin, message, before, block, cancellationToken)
            : null;
        if (followed is not null)
            shown = [followed, .. shown.Where(m => m.Memory.Key != followed.Memory.Key).Take(limit - 1)];
        if (shown.Count == 0)
            return MemoryMatchResult.None;

        var text = new StringBuilder(EntriesLead);
        foreach (var match in shown)
        {
            text.Append("- ").Append(RecallTool.KeyMark(match.Memory.Key)).Append(RecallTool.Heading(match.Memory, zone, today)).Append('\n');
            if (RecallTool.Excerpt(match, cut: match != followed) is { } excerpt)
                text.Append("  ").Append(excerpt).Append('\n');
        }

        var used = shown.Select(m => new MemoryUseRecord(
            m.Memory.Key, m.Memory.Summary,
            m.Found switch
            {
                MemoryFound.Both => MemoryMatchKinds.Both,
                MemoryFound.Meaning => MemoryMatchKinds.Meaning,
                _ => MemoryMatchKinds.Words,
            }, Closed: m.Memory.Private)).ToList();
        return new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    /// <summary>The opening of the reminder's section of saved entries, and its line break.</summary>
    private const string EntriesLead =
        "Saved entries that may bear on this message, best match first. Use one only when it bears on the request; "
        + $"to read all of one, call the '{BaseTools.Recall}' tool with its key.\n";

    /// <summary>Whether <paramref name="reminder"/> lists the entry <paramref name="key"/> as a private one, by its title alone.</summary>
    internal static bool StandsClosed(string? reminder, string key) =>
        reminder is not null && RecallTool.LineOf(reminder, key).Contains(RecallTool.ClosedMark, StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="reminder"/> without the saved entry <paramref name="key"/>, and without its section when that held no other. An entry
    /// is a line that opens with its key and the lines set in under it.
    /// </summary>
    internal static string Without(string reminder, string key)
    {
        var section = reminder.IndexOf(EntriesLead, StringComparison.Ordinal);
        if (section < 0)
            return reminder;

        var (kept, leaves, left) = (new StringBuilder(), false, false);
        var at = section + EntriesLead.Length;
        while (at < reminder.Length)
        {
            var next = reminder.IndexOf('\n', at) is >= 0 and var end ? end + 1 : reminder.Length;
            var line = reminder[at..next];
            if (line.StartsWith("- key ", StringComparison.Ordinal))
                leaves = line.StartsWith("- " + RecallTool.KeyMark(key), StringComparison.Ordinal);
            else if (!line.StartsWith("  ", StringComparison.Ordinal))
                break;
            if (leaves)
                left = true;
            else
                kept.Append(line);
            at = next;
        }

        return !left ? reminder : reminder[..section] + (kept.Length == 0 ? "" : EntriesLead + kept) + reminder[at..];
    }

    /// <summary>
    /// The entry nearest <paramref name="message"/> and the person's message before it read together, over the model's floor, with the
    /// passage of it that fits the two; null when none is, or when what would be shown of it stands in the conversation already.
    /// </summary>
    private async Task<MemoryMatch?> FollowedAsync(
        string subject, string plugin, string message, EarlierMessage before, IReadOnlyCollection<string> block, CancellationToken cancellationToken)
    {
        var nearest = await search.FindAsync(
            new MemoryFind(subject, plugin, before.Text + "\n" + message, MemorySearchCallers.FollowUp, 1) { Shown = block }, cancellationToken);
        if (nearest is not [var match])
            return null;
        var passage = RecallTool.Flat(match.Excerpt);
        // An entry of a title alone, or a private one, is all there is in its line.
        var whole = match.Memory.Private || passage.Length == 0 || passage == RecallTool.Flat(match.Memory.Summary)
            ? "- " + RecallTool.KeyMark(match.Memory.Key)
            : passage;
        return before.Reminders.Any(r => r.Contains(whole, StringComparison.Ordinal)) ? null : match;
    }

    /// <summary>
    /// Whether <paramref name="message"/> may be about what the message before it was: it holds at most <see cref="FollowUpWords"/> content
    /// words, and is more than an answer to the assistant ("thanks a lot", "yes, do it"), which asks for nothing.
    /// </summary>
    internal static bool MayFollowUp(string message)
    {
        if (ContentWords(message).Count > FollowUpWords)
            return false;
        if (message.Contains('?', StringComparison.Ordinal))
            return true;
        var words = Words(message);
        return !words.Any(AnswerWords.Contains) || words.Any(w => !AnswerWords.Contains(w) && !AnswerFillers.Contains(w) && !FunctionWords.Contains(w));
    }

    /// <summary>
    /// The words an answer to the assistant is made of, in English, Spanish and Catalan, accents folded: thanks, a yes or a no, that
    /// something is well, a goodbye.
    /// </summary>
    private static readonly HashSet<string> AnswerWords = new(StringComparer.Ordinal)
    {
        // English
        "thanks", "thank", "cheers", "yes", "yeah", "yep", "yup", "no", "nope", "ok", "okay", "sure", "perfect", "great", "good", "nice",
        "lovely", "fine", "cool", "brilliant", "awesome", "excellent", "wonderful", "exactly", "correct", "alright", "nevermind", "bye", "goodbye",
        // Spanish
        "gracias", "vale", "si", "claro", "genial", "perfecto", "perfecta", "guay", "estupendo", "bien", "bueno", "acuerdo", "exacto", "correcto", "adios",
        // Catalan
        "gracies", "merci", "perfecte", "acord", "entesos", "exacte", "correcte", "fantastic", "adeu",
    };

    /// <summary>What stands beside those words and asks for nothing either: how much, and to go on or leave it.</summary>
    private static readonly HashSet<string> AnswerFillers = new(StringComparer.Ordinal)
    {
        "lot", "much", "go", "ahead", "leave", "never", "mind",
        "muchas", "mil", "hazlo", "dejalo", "igual",
        "moltes", "molt", "fes", "ho", "deixa", "endavant",
    };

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
        foreach (var word in Words(message))
        {
            if (word.Length > 1 && (keepNumbers || !word.All(char.IsDigit)) && !FunctionWords.Contains(word) && !words.Contains(word))
                words.Add(word);
        }

        return words;
    }

    // Every run of letters and digits, folded first: an accent that arrives as a mark of its own would end the word.
    private static List<string> Words(string? message)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in Fold(message ?? string.Empty) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        return words;
    }

    // Lower case with the accents taken off, as the store's index folds them.
    internal static string Fold(string word) => Accents.Fold(word);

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

/// <summary>The person's message before the one a turn answers.</summary>
/// <param name="Text">What they wrote.</param>
/// <param name="Reminders">What stands beside the messages the conversation replays, as the model reads it.</param>
public sealed record EarlierMessage(string Text, IReadOnlyList<string> Reminders);

/// <summary>The reminder's section of saved entries that bear on a message, and those entries with how each was found.</summary>
public sealed record MemoryMatchResult(string? Section, IReadOnlyList<MemoryUseRecord> Used)
{
    /// <summary>No entry bears on the message.</summary>
    public static readonly MemoryMatchResult None = new(null, []);
}
