using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>Where in a bash command a mark stands, which decides how a variable is written in its place.</summary>
internal enum MarkPlace
{
    /// <summary>Where <c>"$NAME"</c> is the value: among the words, or in double quotes.</summary>
    Open,

    /// <summary>In single quotes, which keep <c>$NAME</c> as it is written.</summary>
    Single,

    /// <summary>In a here-document, where a quote is a character like any other.</summary>
    Document,

    /// <summary>In a here-document whose end word is quoted, which keeps <c>$NAME</c> as it is written as well.</summary>
    QuotedDocument,
}

internal static partial class MarkPlaces
{
    /// <summary>The place of what stands at <paramref name="at"/> in <paramref name="command"/>.</summary>
    public static MarkPlace Of(string command, int at)
    {
        // What is open around the place: a double quote, or a parenthesis, in which quotes begin anew.
        var open = new Stack<char>();
        var documents = new Queue<Match>();
        for (var i = 0; i < at; i++)
        {
            var quoted = open.TryPeek(out var around) && around == '"';
            switch (command[i])
            {
                case '\\':
                    i++;
                    break;
                case '\'' when !quoted:
                    var close = command.IndexOf('\'', i + 1);
                    if (close < 0 || close > at)
                        return MarkPlace.Single;
                    i = close;
                    break;
                case '"' when quoted:
                    open.Pop();
                    break;
                case '"':
                    open.Push('"');
                    break;
                case '(' when !quoted || command[i - 1] == '$':
                    open.Push('(');
                    break;
                case ')' when !quoted && open.Count > 0:
                    open.Pop();
                    break;
                case '#' when !quoted && (i == 0 || char.IsWhiteSpace(command[i - 1])):
                    i = Math.Max(i, command.IndexOf('\n', i) - 1);
                    break;
                case '<' when !quoted && Document().Match(command, i) is { Success: true } document:
                    documents.Enqueue(document);
                    i += document.Length - 1;
                    break;
                case '\n' when documents.TryDequeue(out var begun):
                    // It ends with the line that is its word and nothing else.
                    var end = i + 1;
                    while (end < command.Length)
                    {
                        var next = command.IndexOf('\n', end) is >= 0 and var line ? line : command.Length;
                        var isLast = command.AsSpan(end, next - end).TrimStart('\t').SequenceEqual(begun.Groups["word"].ValueSpan);
                        end = next + 1;
                        if (isLast)
                            break;
                    }

                    if (at < end)
                        return begun.Groups["quote"].Length > 0 ? MarkPlace.QuotedDocument : MarkPlace.Document;
                    // The line's end, where another one begins.
                    i = end - 2;
                    break;
            }
        }

        return MarkPlace.Open;
    }

    [GeneratedRegex(@"\G<<-?[ \t]*(?<quote>['""\\]?)(?<word>[\w.-]+)\k<quote>?")]
    private static partial Regex Document();
}
