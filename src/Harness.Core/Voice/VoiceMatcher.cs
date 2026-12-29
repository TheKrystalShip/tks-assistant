using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Voice;

/// <summary>What a whole utterance matched.</summary>
/// <param name="Kind">One of <see cref="VoiceBecame"/>: <c>close</c>, <c>stop</c>, <c>repeat</c>, <c>cancel</c>, <c>mute</c>, <c>unmute</c> or <c>command</c>.</param>
/// <param name="Call">The agent's command and its arguments, for <c>command</c>.</param>
internal sealed record VoiceMatch(string Kind, VoiceCommandCall? Call = null);

/// <summary>
/// Reads an utterance against the harness's common commands and an agent's own, with no model. A command counts only as
/// the whole utterance (case and punctuation folded away), so a command inside a sentence said to somebody in the room runs
/// nothing. A phrase is a pattern of words with typed slots, <c>{minutes:number}</c> or <c>{what:text}</c>.
/// </summary>
internal sealed class VoiceMatcher
{
    /// <summary>The names of the common commands, which an agent's may not take.</summary>
    public static readonly IReadOnlyList<string> CommonNames = ["close", "stop", "repeat", "cancel", "mute", "unmute", "quiet", "speak"];

    /// <summary>
    /// The common set. <c>close</c> ends the session; the matcher reads
    /// it before <c>stop</c>, which is only ever the whole utterance, so "stop listening" is never a stop.
    /// </summary>
    public static IReadOnlyList<VoiceCommand> Common { get; } =
    [
        new() { Name = "close", Phrases = ["stop listening", "that's all", "that is all", "that will be all", "goodbye", "bye", "bye bye"] },
        new() { Name = "stop", Phrases = ["stop", "stop it", "stop that", "stop talking"] },
        new() { Name = "repeat", Phrases = ["repeat", "repeat that", "say that again", "say it again", "what was that"] },
        new() { Name = "cancel", Phrases = ["cancel", "cancel that"] },
        new() { Name = "mute", Phrases = ["mute", "mute yourself", "mute the microphone", "mute the mic", "mute my mic"] },
        new() { Name = "unmute", Phrases = ["unmute", "un-mute", "unmute yourself", "unmute the microphone", "unmute the mic", "unmute my mic"] },
    ];

    // What a recogniser writes for a command that is not the word: "Council." for "Cancel." The forms are matched and never
    // shown beside the phrases.
    private static readonly Dictionary<string, string[]> Misheard = new(StringComparer.Ordinal)
    {
        ["cancel"] = ["council"],
        ["mute"] = ["mute the microphones"],
        ["unmute"] = ["on mute", "unmute the microphones"],
    };

    private readonly List<(string Kind, List<Pattern> Patterns)> _common = [];
    private readonly List<(string Name, List<Pattern> Patterns)> _agent = [];

    /// <summary>A matcher for the common set and <paramref name="agent"/>'s commands; a phrase that does not parse is left out.</summary>
    /// <param name="words">What the person says for some of the common set (<see cref="VoiceOpen.Words"/>).</param>
    public VoiceMatcher(IReadOnlyList<VoiceCommand>? agent, IReadOnlyDictionary<string, IReadOnlyList<string>>? words = null)
    {
        var own = CommandsOf(words);
        foreach (var command in own)
            _common.Add((command.Name, command.Phrases.Select(Pattern.Parse).OfType<Pattern>().ToList()));
        foreach (var command in Common.Where(c => own.All(o => o.Name != c.Name)))
        {
            var patterns = command.Phrases.Select(Pattern.Parse).OfType<Pattern>().ToList();
            if (Misheard.TryGetValue(command.Name, out var forms))
                patterns.AddRange(forms.Select(Pattern.Parse).OfType<Pattern>());
            _common.Add((command.Name, patterns));
        }

        foreach (var command in agent ?? [])
            if (!CommonNames.Contains(command.Name, StringComparer.Ordinal))
                _agent.Add((command.Name, command.Phrases.Select(Pattern.Parse).OfType<Pattern>().ToList()));
    }

    /// <summary>The common commands with the person's own words, those alone that can be matched.</summary>
    public static IReadOnlyList<VoiceCommand> CommandsOf(IReadOnlyDictionary<string, IReadOnlyList<string>>? words) =>
    [
        .. (words ?? new Dictionary<string, IReadOnlyList<string>>()).Where(w => CommonNames.Contains(w.Key, StringComparer.Ordinal))
            .Select(w => new VoiceCommand { Name = w.Key, Phrases = [.. (w.Value ?? []).Where(p => Pattern.Fault(p) is null && !p.Contains('{', StringComparison.Ordinal))] })
            .Where(c => c.Phrases.Count > 0),
    ];

    /// <summary>
    /// The commands of <paramref name="commands"/> that can be matched, and for each one that cannot, its name and why. A
    /// command with any fault is left out whole; the rest stand.
    /// </summary>
    public static (IReadOnlyList<VoiceCommand> Kept, IReadOnlyList<(string Name, string Why)> Dropped) Check(IReadOnlyList<VoiceCommand>? commands)
    {
        var kept = new List<VoiceCommand>();
        var dropped = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in commands ?? [])
        {
            var name = command.Name ?? "";
            string? fault = null;
            if (name.Length is 0 or > 40 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-'))
                fault = "the name is lowercase letters, digits, '-' and '_', at most 40 characters";
            else if (CommonNames.Contains(name, StringComparer.Ordinal))
                fault = "the name is one of the harness's own commands";
            else if (command.Phrases is not { Count: > 0 })
                fault = "it has no phrase";
            else if (command.Phrases.Select(p => (Phrase: p, Fault: Pattern.Fault(p))).FirstOrDefault(p => p.Fault is not null) is { Fault: not null } bad)
                fault = $"\"{bad.Phrase}\" {bad.Fault}";
            else if (!seen.Add(name))
                fault = "it is declared twice";

            if (fault is null)
                kept.Add(command);
            else
                dropped.Add((name, fault));
        }

        return (kept, dropped);
    }

    /// <summary>What the whole of <paramref name="text"/> is, or null when it is no command.</summary>
    public VoiceMatch? Match(string? text)
    {
        var words = VoiceText.Words(text);
        if (words.Count == 0)
            return null;

        foreach (var (kind, patterns) in _common)
            if (patterns.Any(p => p.Match(words) is not null))
                return new VoiceMatch(kind);

        foreach (var (name, patterns) in _agent)
            foreach (var pattern in patterns)
                if (pattern.Match(words) is { } args)
                    return new VoiceMatch(VoiceBecame.Command, new VoiceCommandCall { Name = name, Args = args });

        return null;
    }

    /// <summary>
    /// The sentence of <paramref name="text"/> that is <c>unmute</c>, as it was written; null when none is. With a voice playing
    /// in the room a recogniser writes the room around the word ("him. Unmute. Have a"), so a session that is muted reads each
    /// sentence by itself. A sentence that holds the word among others is none.
    /// </summary>
    public string? Unmute(string? text) =>
        (text ?? "").Split(SentenceEnds, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(sentence => Match(sentence)?.Kind == VoiceBecame.Unmute);

    private static readonly char[] SentenceEnds = ['.', '!', '?', '…', '\n'];

    /// <summary>One phrase as words and slots.</summary>
    private sealed class Pattern
    {
        private readonly List<Part> _parts;

        private Pattern(List<Part> parts) => _parts = parts;

        private sealed record Part(string? Word, string? Slot, string? Kind);

        public static Pattern? Parse(string phrase) => Fault(phrase) is null ? new Pattern(Read(phrase)) : null;

        /// <summary>Why the phrase cannot be matched; null when it can.</summary>
        public static string? Fault(string? phrase)
        {
            if (string.IsNullOrWhiteSpace(phrase))
                return "is empty";

            var slots = new HashSet<string>(StringComparer.Ordinal);
            var any = false;
            Part? before = null;
            foreach (var segment in phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var open = segment.Contains('{', StringComparison.Ordinal);
                var close = segment.Contains('}', StringComparison.Ordinal);
                if (open != close || (open && (!segment.StartsWith('{') || !segment.EndsWith('}'))))
                    return "has a slot that is not written {name:number} or {name:text}";

                if (!open)
                {
                    var words = VoiceText.Words(segment);
                    any |= words.Count > 0;
                    if (words.Count > 0)
                        before = new Part(words[0], null, null);
                    continue;
                }

                var inner = segment[1..^1].Split(':');
                if (inner.Length != 2 || inner[0].Length == 0 || !inner[0].All(char.IsAsciiLetterOrDigit)
                    || inner[1] is not (VoiceSlotKinds.Number or VoiceSlotKinds.Text))
                    return "has a slot that is not written {name:number} or {name:text}";
                if (!slots.Add(inner[0]))
                    return $"names the slot '{inner[0]}' twice";
                if (before is { Slot: not null })
                    return "puts two slots side by side";
                before = new Part(null, inner[0], inner[1]);
            }

            return any ? null : "has no word, only slots";
        }

        private static List<Part> Read(string phrase)
        {
            var parts = new List<Part>();
            foreach (var segment in phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.StartsWith('{'))
                {
                    var inner = segment[1..^1].Split(':');
                    parts.Add(new Part(null, inner[0], inner[1]));
                }
                else
                {
                    parts.AddRange(VoiceText.Words(segment).Select(w => new Part(w, null, null)));
                }
            }

            return parts;
        }

        /// <summary>The slots' values when the pattern is the whole of <paramref name="words"/>; null otherwise.</summary>
        public Dictionary<string, VoiceArgument>? Match(IReadOnlyList<string> words)
        {
            var args = new Dictionary<string, VoiceArgument>(StringComparer.Ordinal);
            return Walk(0, 0, words, args) ? args : null;
        }

        private bool Walk(int part, int at, IReadOnlyList<string> words, Dictionary<string, VoiceArgument> args)
        {
            if (part == _parts.Count)
                return at == words.Count;

            var current = _parts[part];
            if (current.Word is { } word)
                return at < words.Count && words[at] == word && Walk(part + 1, at + 1, words, args);

            var most = current.Kind == VoiceSlotKinds.Number ? Math.Min(VoiceText.MaxNumberWords, words.Count - at) : words.Count - at;
            for (var length = 1; length <= most; length++)
            {
                VoiceArgument? value = null;
                if (current.Kind == VoiceSlotKinds.Number)
                {
                    if (VoiceText.Number(words, at, length) is { } number)
                        value = VoiceArgument.OfNumber(number);
                }
                else
                {
                    value = VoiceArgument.OfText(string.Join(' ', words.Skip(at).Take(length)));
                }

                if (value is null)
                    continue;

                args[current.Slot!] = value;
                if (Walk(part + 1, at + length, words, args))
                    return true;
                args.Remove(current.Slot!);
            }

            return false;
        }
    }
}
