using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The values hidden from what the assistant reads, and the marks that stand in their places: <c>[secret STRIPE_KEY]</c>. A
/// value is found whole, exactly as it is written, wherever it stands; one that was encoded, or cut by the command itself,
/// is not. Of values that overlap in a text no part of any is left.
/// </summary>
internal sealed partial class SecretSet
{
    /// <summary>The fewest characters a hidden value has: hiding <c>true</c> and <c>5432</c> would empty every result of them.</summary>
    public const int LeastLength = 8;

    /// <summary>A set that hides nothing.</summary>
    public static SecretSet Empty { get; } = new([]);

    private readonly Patterns<char> _text;
    private readonly Patterns<byte> _bytes;

    /// <param name="values">Each value with the name its mark says. Of two with one value the first names it.</param>
    public SecretSet(IEnumerable<(string Name, string Value)> values)
    {
        var kept = values.SelectMany(v => Texts(v.Value).Select(text => (v.Name, Value: text)))
            .DistinctBy(v => v.Value, StringComparer.Ordinal)
            .OrderByDescending(v => v.Value.Length)
            .ToList();
        _text = new Patterns<char>([.. kept.Select(v => (v.Value.ToCharArray(), Mark(v.Name).ToCharArray()))], chars => SearchValues.Create(chars));
        _bytes = new Patterns<byte>(
            [.. kept.Select(v => (Encoding.UTF8.GetBytes(v.Value), Encoding.UTF8.GetBytes(Mark(v.Name))))], bytes => SearchValues.Create(bytes));
    }

    /// <summary>Whether it hides nothing.</summary>
    public bool IsEmpty => _text.IsEmpty;

    /// <summary>What stands in the place of the value named <paramref name="name"/>.</summary>
    public static string Mark(string name) => $"[secret {name}]";

    /// <summary>The names of the marks <paramref name="text"/> holds, whether or not anything is hidden under them now.</summary>
    public static IReadOnlyList<string> MarksIn(string text) =>
        [.. AMark().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Where <paramref name="text"/> may be cut near <paramref name="at"/> without leaving a part of a mark: there, or at the
    /// <paramref name="end"/> or the start of the mark it falls in.
    /// </summary>
    public static int Beside(string text, int at, bool end)
    {
        foreach (var mark in AMark().EnumerateMatches(text))
        {
            if (mark.Index >= at)
                break;
            if (mark.Index + mark.Length > at)
                return end ? mark.Index + mark.Length : mark.Index;
        }

        return at;
    }

    /// <summary><paramref name="text"/>, a whole one, with a mark in the place of each hidden value.</summary>
    public string Hide(string text)
    {
        if (IsEmpty || !_text.MayHold(text))
            return text;
        var hidden = new ArrayBufferWriter<char>(text.Length);
        var covered = default(Covered<char>);
        _text.Hide(text, hidden, ref covered, more: false, cutShort: false);
        return hidden.WrittenSpan.SequenceEqual(text) ? text : new string(hidden.WrittenSpan);
    }

    /// <summary>
    /// Writes <paramref name="piece"/> of a longer text to <paramref name="hidden"/> with the marks in place, and answers how many
    /// of its last bytes it kept back: they may be the start of a value whose rest is still to come, so they go in front of the
    /// next piece, and <paramref name="covered"/> says what of them a mark stands for already. The <paramref name="last"/> piece keeps
    /// nothing back, and hides a value the text's end cut short, once <see cref="LeastLength"/> of it stands there.
    /// </summary>
    public int Hide(ReadOnlySpan<byte> piece, IBufferWriter<byte> hidden, ref Covered<byte> covered, bool last) =>
        _bytes.Hide(piece, hidden, ref covered, more: !last, cutShort: last);

    // The texts a value is found by. One over several lines, as a key's is, is hidden line by line: read numbers lines, and a command
    // may show some of them. A program may make those lines of a value written on one, with "\n" or a blank for each line's end. What
    // opens and closes such a key is the same in every one.
    private static IEnumerable<string> Texts(string value) =>
        value.Split('\n')
            .SelectMany(line => (string[])[line, .. LineEnd().Split(line)])
            .SelectMany(line => Armour().IsMatch(line) ? [line, .. Armour().Split(line).SelectMany(part => part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))] : (string[])[line])
            .Select(text => text.TrimEnd('\\').Trim())
            .Where(text => text.Length >= LeastLength && Armour().Replace(text, "").Length > 0);

    [GeneratedRegex(@"(?:\\r)?\\n|\\r")]
    private static partial Regex LineEnd();

    [GeneratedRegex(@"-----(?:BEGIN|END) [^\n-]+-----")]
    private static partial Regex Armour();

    [GeneratedRegex(@"\[secret ([A-Za-z_][A-Za-z0-9_.-]*)\]")]
    private static partial Regex AMark();

    /// <summary>How much of the start of a text a mark already written stands for, and which.</summary>
    internal readonly record struct Covered<T>(int Length, T[]? Mark);

    /// <summary>The values in one unit of text, characters or bytes, longest first.</summary>
    private sealed class Patterns<T>
        where T : unmanaged, IBinaryInteger<T>
    {
        private readonly (T[] Value, T[] Mark)[] _values;
        private readonly SearchValues<T>? _starts;

        // The values by their first two units, and which such pairs there are: at most places of a text no value is compared at all.
        private readonly Dictionary<int, int[]> _byPair;
        private readonly ulong[] _pairs = new ulong[(ushort.MaxValue + 1) / 64];

        public Patterns((T[] Value, T[] Mark)[] values, Func<T[], SearchValues<T>> search)
        {
            _values = values;
            _starts = values.Length == 0 ? null : search([.. values.Select(v => v.Value[0]).Distinct()]);
            _byPair = Enumerable.Range(0, values.Length).GroupBy(i => Pair(values[i].Value[0], values[i].Value[1])).ToDictionary(g => g.Key, g => g.ToArray());
            foreach (var pair in _byPair.Keys)
                _pairs[pair / 64] |= 1UL << (pair % 64);
        }

        private static int Pair(T first, T second) => ((int.CreateTruncating(first) << 8) ^ int.CreateTruncating(second)) & ushort.MaxValue;

        public bool IsEmpty => _values.Length == 0;

        public bool MayHold(ReadOnlySpan<T> text)
        {
            foreach (var (value, _) in _values)
                if (text.IndexOf(value) >= 0)
                    return true;
            return false;
        }

        public int Hide(ReadOnlySpan<T> text, IBufferWriter<T> hidden, ref Covered<T> covered, bool more, bool cutShort)
        {
            // Up to here the text is written, or a mark that is stands for it.
            var settled = covered.Length;
            var mark = covered.Mark;
            covered = default;
            for (var at = 0; _starts is not null && at < text.Length; at++)
            {
                var next = text[at..].IndexOfAny(_starts);
                if (next < 0)
                    break;

                at += next;
                var rest = text[at..];
                var (match, cut) = StartOf(rest);
                // A longer value may still be coming, whatever shorter one already stands here.
                if (cut >= 0 && more)
                {
                    if (at > settled)
                        hidden.Write(text[settled..at]);
                    covered = new Covered<T>(Math.Max(0, settled - at), mark);
                    return rest.Length;
                }

                var end = match < 0 ? 0 : at + _values[match].Value.Length;
                if (cut >= 0 && cutShort && rest.Length >= LeastLength && end < text.Length)
                    (match, end) = (cut, text.Length);
                if (end <= settled)
                    continue;

                if (at >= settled)
                    hidden.Write(text[settled..at]);
                if (at >= settled || !_values[match].Mark.AsSpan().SequenceEqual(mark))
                    hidden.Write(mark = _values[match].Mark);
                settled = end;
            }

            if (settled < text.Length)
                hidden.Write(text[settled..]);
            return 0;
        }

        // The longest value that stands at the start of the text, and one the text ends within; -1 for none.
        private (int Match, int Cut) StartOf(ReadOnlySpan<T> text)
        {
            var (match, cut) = (-1, -1);
            if (text.Length == 1)
            {
                for (var i = 0; i < _values.Length && cut < 0; i++)
                    if (_values[i].Value[0] == text[0])
                        cut = i;
                return (match, cut);
            }

            var pair = Pair(text[0], text[1]);
            if ((_pairs[pair / 64] & (1UL << (pair % 64))) == 0)
                return (match, cut);
            foreach (var i in _byPair[pair])
            {
                var value = _values[i].Value.AsSpan();
                if (text.StartsWith(value))
                    return (i, cut);
                if (cut < 0 && text.Length < value.Length && value.StartsWith(text))
                    cut = i;
            }

            return (match, cut);
        }
    }
}

/// <summary>
/// Hides the values in text that arrives in pieces, as a running command's output does. A value cut in two between pieces is
/// found all the same: the end of a piece that may be the start of one waits for the next.
/// </summary>
/// <param name="secrets">The values as they are known when a piece arrives.</param>
internal sealed class SecretStream(Func<SecretSet> secrets)
{
    private byte[] _kept = [];
    private SecretSet.Covered<byte> _covered;

    /// <summary>What may be shown now of <paramref name="piece"/> and of what waited before it.</summary>
    public byte[] Take(ReadOnlySpan<byte> piece) => Hide(piece, last: false);

    /// <summary>What still waited when the text ended.</summary>
    public byte[] End() => Hide([], last: true);

    private byte[] Hide(ReadOnlySpan<byte> piece, bool last)
    {
        byte[] whole = [.. _kept, .. piece];
        if (whole.Length == 0)
            return whole;
        var hidden = new ArrayBufferWriter<byte>(whole.Length);
        _kept = secrets().Hide(whole, hidden, ref _covered, last) is var waits and > 0 ? whole[^waits..] : [];
        return hidden.WrittenSpan.ToArray();
    }
}
