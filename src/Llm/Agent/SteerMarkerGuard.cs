using System.Text;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Keeps the steering marker out of a reply as it streams. A reply never carries the marker: a line that is the open
/// marker, a bracketed lookalike of it, or the close marker is dropped with its line break, wherever it stands, and every
/// other line passes. The start of each line is held back while it could still become such a line, so what reaches the
/// stream and what is recorded are the same text.
/// </summary>
internal sealed class SteerMarkerGuard
{
    private const string OpenStart = "[OUT-OF-BAND USER MESSAGE";
    private const string CloseStart = "[/OUT-OF-BAND USER MESSAGE";

    private readonly StringBuilder _held = new();
    private bool _passing;
    private bool _dropping;

    /// <summary>Takes the next piece of the reply and returns the text that may be shown now.</summary>
    public string Feed(string delta)
    {
        var shown = new StringBuilder();
        foreach (var c in delta)
            Step(c, shown);
        return shown.ToString();
    }

    /// <summary>The reply has ended: what is still held is shown, unless it is a marker line or only line breaks.</summary>
    public string Finish()
    {
        // A line still held at the end is a prefix of a marker and no marker; the breaks before a dropped line go with it.
        var rest = _held.ToString();
        _held.Clear();
        _passing = false;
        _dropping = false;
        return string.IsNullOrWhiteSpace(rest) ? "" : rest;
    }

    private void Step(char c, StringBuilder shown)
    {
        if (_dropping)
        {
            if (c == '\n')
                _dropping = false;
            return;
        }

        // A line's break is held with the next line's start, so a marker line at the end leaves no break behind it.
        if (_passing)
        {
            if (c == '\n')
            {
                _passing = false;
                _held.Append(c);
            }
            else
            {
                shown.Append(c);
            }

            return;
        }

        _held.Append(c);
        var held = _held.ToString();
        var body = held.TrimStart();
        if (body.Length == 0)
            return;
        if (c == '\n')
        {
            // The line ended as a prefix of a marker: it is no marker, and its break waits with the next line.
            shown.Append(held, 0, held.Length - 1);
            _held.Clear().Append('\n');
            return;
        }

        switch (Candidate(body))
        {
            case Candidate_.Yes:
                _held.Clear().Append(held, 0, held.Length - body.Length);
                _dropping = true;
                break;
            case Candidate_.No:
                shown.Append(held);
                _held.Clear();
                _passing = true;
                break;
        }
    }

    private enum Candidate_ { No, Maybe, Yes }

    private static Candidate_ Candidate(string body)
    {
        foreach (var start in (ReadOnlySpan<string>)[OpenStart, CloseStart])
        {
            if (body.StartsWith(start, StringComparison.Ordinal))
                return Candidate_.Yes;
            if (start.StartsWith(body, StringComparison.Ordinal))
                return Candidate_.Maybe;
        }

        return Candidate_.No;
    }
}
