using System.Text;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Keeps the steering marker out of a reply as it streams. A reply never carries the marker: a leading line that is
/// the open marker, a bracketed lookalike of it, or the close marker is dropped, and the rest passes. The start of a
/// reply is held back while it could still become such a line, so what reaches the stream and what is recorded are the
/// same text.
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
        if (_passing)
            return delta;
        if (_dropping)
        {
            var end = delta.IndexOf('\n');
            if (end < 0)
                return "";
            _dropping = false;
            delta = delta[(end + 1)..];
        }

        _held.Append(delta);
        return Settle(final: false);
    }

    /// <summary>The reply has ended: what is still held is shown, unless it is a marker line.</summary>
    public string Finish()
    {
        if (_passing || _dropping)
            return "";
        return Settle(final: true);
    }

    private string Settle(bool final)
    {
        while (true)
        {
            var text = _held.ToString();
            var body = text.TrimStart();
            if (body.Length == 0)
            {
                if (!final)
                    return "";
                _held.Clear();
                return text;
            }

            var marker = Candidate(body);
            if (marker == Candidate_.No)
            {
                _passing = true;
                _held.Clear();
                return text;
            }

            var newline = body.IndexOf('\n');
            if (marker == Candidate_.Maybe && newline < 0 && !final)
                return "";

            // A marker line is dropped whole, with its line break; a line still open at the reply's end is dropped too.
            if (marker == Candidate_.Yes)
            {
                _held.Clear();
                if (newline < 0)
                {
                    _dropping = !final;
                    return "";
                }

                _held.Append(body.AsSpan(newline + 1));
                continue;
            }

            // The reply ended inside a prefix of a marker: it is not one.
            _passing = true;
            _held.Clear();
            return text;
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
