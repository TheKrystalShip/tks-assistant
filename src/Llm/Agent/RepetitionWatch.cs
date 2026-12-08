using System.Text;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Watches a stream for a generation stuck repeating one short piece of text, the way gemma4 reopens an
/// empty thought channel (<c>&lt;|channel&gt;thought\n</c>) over and over after a tool result until its
/// token cap. Such a loop is a few tokens long with a line break inside and runs for minutes; the watch
/// names it within a few hundred characters.
/// <para>
/// A loop is the stream's tail being one piece of at most <see cref="MaxUnit"/> characters repeated at
/// least <see cref="MinRepeats"/> times back to back, over at least <see cref="MinSpan"/> characters.
/// Text a person would read never has that shape; a table rule or a short repeated word falls under the
/// span.
/// </para>
/// </summary>
public sealed class RepetitionWatch
{
    /// <summary>The longest piece a loop repeats.</summary>
    public const int MaxUnit = 64;

    /// <summary>How many times the piece repeats back to back before the stream is a loop.</summary>
    public const int MinRepeats = 12;

    /// <summary>The fewest characters the repetition covers before the stream is a loop.</summary>
    public const int MinSpan = 320;

    private const int Kept = MaxUnit * MinRepeats + MinSpan;

    private readonly StringBuilder _tail = new();

    /// <summary>
    /// <paramref name="text"/> without the loop it ends in: what stands before the repeated piece, or the text itself when it
    /// ends in none.
    /// </summary>
    public static string WithoutLoop(string text)
    {
        var watch = new RepetitionWatch();
        if (!watch.Observe(text) || watch.Loop is not { Length: > 0 } unit)
            return text;
        var end = text.Length;
        while (end >= unit.Length && string.CompareOrdinal(text, end - unit.Length, unit, 0, unit.Length) == 0)
            end -= unit.Length;
        return text[..end].TrimEnd();
    }

    /// <summary>The repeated piece once a loop is seen; null until then.</summary>
    public string? Loop { get; private set; }

    /// <summary>Adds <paramref name="delta"/> to the stream; true once the stream is a loop.</summary>
    public bool Observe(string? delta)
    {
        if (Loop is not null)
            return true;
        if (string.IsNullOrEmpty(delta))
            return false;

        _tail.Append(delta);
        if (_tail.Length > Kept)
            _tail.Remove(0, _tail.Length - Kept);
        if (_tail.Length < MinSpan)
            return false;

        var text = _tail.ToString();
        for (var unit = 1; unit <= MaxUnit; unit++)
        {
            var span = Math.Max(MinSpan, unit * MinRepeats);
            span -= span % unit;
            if (span > text.Length)
                break;
            if (Repeats(text, unit, span))
            {
                Loop = text[^unit..];
                return true;
            }
        }

        return false;
    }

    // Whether the last `span` characters are the last `unit` characters repeated.
    private static bool Repeats(string text, int unit, int span)
    {
        var end = text.Length;
        for (var i = end - unit - 1; i >= end - span; i--)
        {
            if (text[i] != text[i + unit])
                return false;
        }

        return true;
    }
}
