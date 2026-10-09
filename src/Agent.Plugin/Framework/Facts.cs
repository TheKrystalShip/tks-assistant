using System.Globalization;
using System.Text;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Writes the facts of a tool's result the way the model should read them, one per line. A value that
/// was not measured is written as <c>unknown</c>: never as zero, blank or an empty list, because the
/// model fills a blank with a guess.
/// </summary>
public sealed class Facts
{
    /// <summary>What an absent value is written as.</summary>
    public const string Unknown = "unknown";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly StringBuilder _text = new();

    /// <summary>Whether nothing has been written.</summary>
    public bool IsEmpty => _text.Length == 0;

    /// <summary>A line of prose, written as given.</summary>
    public Facts Text(string line) => Append(line);

    /// <summary>An empty line between two groups of facts.</summary>
    public Facts Blank() => Append("");

    /// <summary><c>Label: value</c>, or <c>Label: unknown</c> when the value is null or blank.</summary>
    public Facts Line(string label, string? value) =>
        Append($"{label}: {(string.IsNullOrWhiteSpace(value) ? Unknown : value)}");

    /// <summary><c>Label: 12%</c> for a whole number and its unit; <c>Label: unknown</c> when null.</summary>
    public Facts Line(string label, long? value, string unit = "") =>
        Line(label, value is { } v ? v.ToString("0", Invariant) + unit : null);

    /// <summary><c>Label: 12.5%</c> for a number and its unit, at most two decimals unless <paramref name="format"/> says otherwise; <c>Label: unknown</c> when null.</summary>
    public Facts Line(string label, double? value, string unit = "", string format = "0.##") =>
        Line(label, value is { } v ? v.ToString(format, Invariant) + unit : null);

    /// <summary><c>Label: yes</c> or <c>Label: no</c>; <c>Label: unknown</c> when null.</summary>
    public Facts Line(string label, bool? value, string yes = "yes", string no = "no") =>
        Line(label, value is { } v ? (v ? yes : no) : null);

    /// <summary>The time in the form the harness's own clock reads (<c>2026-10-09 16:03 +02:00</c>); <c>Label: unknown</c> when null.</summary>
    public Facts Line(string label, DateTimeOffset? value, string format = "yyyy-MM-dd HH:mm zzz") =>
        Line(label, value?.ToString(format, Invariant));

    /// <summary>
    /// <c>Label: a, b, c</c>; <c>Label: unknown</c> when the list was not read (null), and
    /// <paramref name="whenEmpty"/> when it was read and holds nothing.
    /// </summary>
    public Facts Line(string label, IEnumerable<string>? values, string whenEmpty = "none")
    {
        if (values is null)
            return Line(label, (string?)null);

        var joined = string.Join(", ", values);
        return Line(label, joined.Length == 0 ? whenEmpty : joined);
    }

    /// <summary>The facts as text, one per line.</summary>
    public override string ToString() => _text.ToString().TrimEnd();

    private Facts Append(string line)
    {
        _text.Append(line).Append('\n');
        return this;
    }
}
