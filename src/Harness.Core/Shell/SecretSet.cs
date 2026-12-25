using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The values hidden from what the assistant reads, and the marks that stand in their places: <c>[secret STRIPE_KEY]</c>. A
/// value is found whole, exactly as it is written, wherever it stands; one that was encoded, or cut by the command itself,
/// is not.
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
        var kept = values.SelectMany(v => Lines(v.Value).Select(line => (v.Name, Value: line)))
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

    /// <summary><paramref name="text"/>, a whole one, with a mark in the place of each hidden value.</summary>
    public string Hide(string text)
    {
        if (IsEmpty || !_text.MayHold(text))
            return text;
        var hidden = new ArrayBufferWriter<char>(text.Length);
        _text.Hide(text, hidden, more: false, cutShort: false);
        return hidden.WrittenSpan.SequenceEqual(text) ? text : new string(hidden.WrittenSpan);
    }

    /// <summary>
    /// Writes <paramref name="piece"/> of a longer text to <paramref name="hidden"/> with the marks in place, and answers how many
    /// of its last bytes it kept back: they may be the start of a value whose rest is still to come, so they go in front of the
    /// next piece. The <paramref name="last"/> piece keeps nothing back, and hides a value the text's end cut short, once half of
    /// it stands there.
    /// </summary>
    public int Hide(ReadOnlySpan<byte> piece, IBufferWriter<byte> hidden, bool last) => _bytes.Hide(piece, hidden, more: !last, cutShort: last);

    // A value over several lines, as a key's is, is hidden line by line: read numbers lines, and a command may show some of
    // them. What opens and closes such a key is the same in every one.
    private static IEnumerable<string> Lines(string value) =>
        value.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l.Trim().Length >= LeastLength && !l.StartsWith("-----", StringComparison.Ordinal));

    [GeneratedRegex(@"\[secret ([A-Za-z_][A-Za-z0-9_.-]*)\]")]
    private static partial Regex AMark();

    /// <summary>The values in one unit of text, characters or bytes, longest first.</summary>
    private sealed class Patterns<T>
        where T : unmanaged, IEquatable<T>
    {
        private readonly (T[] Value, T[] Mark)[] _values;
        private readonly SearchValues<T>? _starts;

        public Patterns((T[] Value, T[] Mark)[] values, Func<T[], SearchValues<T>> search)
        {
            _values = values;
            _starts = values.Length == 0 ? null : search([.. values.Select(v => v.Value[0]).Distinct()]);
        }

        public bool IsEmpty => _values.Length == 0;

        public bool MayHold(ReadOnlySpan<T> text)
        {
            foreach (var (value, _) in _values)
                if (text.IndexOf(value) >= 0)
                    return true;
            return false;
        }

        public int Hide(ReadOnlySpan<T> text, IBufferWriter<T> hidden, bool more, bool cutShort)
        {
            var from = 0;
            var at = 0;
            while (_starts is not null && at < text.Length)
            {
                var next = text[at..].IndexOfAny(_starts);
                if (next < 0)
                    break;

                at += next;
                var rest = text[at..];
                var match = -1;
                var cut = -1;
                for (var i = 0; i < _values.Length && match < 0; i++)
                {
                    var value = _values[i].Value.AsSpan();
                    if (rest.StartsWith(value))
                        match = i;
                    else if (cut < 0 && rest.Length < value.Length && value.StartsWith(rest))
                        cut = i;
                }

                // A longer value may still be coming, whatever shorter one already stands here.
                if (cut >= 0 && more)
                {
                    hidden.Write(text[from..at]);
                    return rest.Length;
                }

                if (cutShort && match < 0 && cut >= 0 && rest.Length >= Math.Max(LeastLength, _values[cut].Value.Length / 2))
                {
                    hidden.Write(text[from..at]);
                    hidden.Write(_values[cut].Mark);
                    return 0;
                }

                if (match < 0)
                {
                    at++;
                    continue;
                }

                hidden.Write(text[from..at]);
                hidden.Write(_values[match].Mark);
                at += _values[match].Value.Length;
                from = at;
            }

            hidden.Write(text[from..]);
            return 0;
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
        _kept = secrets().Hide(whole, hidden, last) is var waits and > 0 ? whole[^waits..] : [];
        return hidden.WrittenSpan.ToArray();
    }
}
