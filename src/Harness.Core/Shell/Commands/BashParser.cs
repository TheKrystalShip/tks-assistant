using System.Globalization;
using System.Text;

namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>
/// Reads a bash command into its parts, so that what it runs is known by its structure and never by a pattern over its text:
/// quoted text is an argument, and a command within <c>$( )</c>, a loop or a pipe is a command.
/// </summary>
internal sealed class BashParser
{
    private const int MostNested = 200;

    private static readonly string[] Ends = ["then", "do", "done", "fi", "else", "elif", "esac", "}"];

    private readonly string _text;
    private readonly List<(BashRedirect Redirect, string End, bool Literal, bool Tabs)> _documents = [];
    private readonly List<BashNode> _read = [];
    private int _at;
    private int _depth;

    private BashParser(string text, int depth)
    {
        _text = text;
        _depth = depth;
    }

    /// <summary>
    /// The commands of <paramref name="text"/>. Of one with a quote that never ends or a parenthesis where none can stand, as a
    /// wrong quote leaves behind, the commands before that one: bash reads line by line, and runs nothing from there on.
    /// </summary>
    /// <exception cref="BashSyntaxException"><paramref name="text"/> cannot be read.</exception>
    public static BashNode Parse(string text)
    {
        var parser = new BashParser(text.Replace("\r\n", "\n", StringComparison.Ordinal), 0);
        BashNode all;
        try
        {
            all = parser.List();
        }
        catch (BashSyntaxException ex) when (ex.Stopped == parser)
        {
            return new BashSequence(parser._read);
        }

        return parser._at >= parser._text.Length || parser.Now == ')' ? all : throw parser.Fault($"unexpected {parser.Now}");
    }

    // ---- what runs ----------------------------------------------------------------------------

    private BashNode List()
    {
        Deeper();
        var commands = _depth == 1 ? _read : [];
        while (true)
        {
            Gap();
            if (AtEnd || Now == ')' || At(";;") || At(";&") || Ends.Contains(PeekWord()))
                break;
            commands.Add(AndOr());
            Blank();
            if (AtEnd)
                break;
            if (Now == '\n' || (Now == ';' && Next is not (';' or '&')))
                Step();
            else if (Now == '&')
                Step();
            else if (Now != ')' && !At(";;") && !At(";&") && !Ends.Contains(PeekWord()))
                throw Fault($"unexpected {Now}");
        }

        _depth--;
        return commands is [var only] ? only : new BashSequence(commands);
    }

    private BashNode AndOr()
    {
        var left = Pipeline();
        while (true)
        {
            Blank();
            var and = At("&&");
            if (!and && !At("||"))
                return left;
            _at += 2;
            Gap();
            var right = Pipeline();
            left = and ? new BashSequence([left, right]) : new BashOtherwise(left, right);
        }
    }

    private BashNode Pipeline()
    {
        Blank();
        while (PeekWord() is "!" or "time" or "coproc" && PeekWord() is { } word)
        {
            // "time -p" times what follows as "time" does; the word alone is the command of that name.
            _at += word.Length;
            Blank();
            if (word == "time" && PeekWord() == "-p")
            {
                _at += 2;
                Blank();
            }

            if (AtEnd || Now is '\n' or ';' or '|' or ')')
                return new BashSequence([]);
        }

        var stages = new List<BashNode> { Command() };
        while (true)
        {
            Blank();
            if (AtEnd || Now != '|' || Next == '|')
                return stages is [var only] ? only : new BashPipeline(stages);
            Step();
            if (!AtEnd && Now == '&')
                Step();
            Gap();
            stages.Add(Command());
        }
    }

    private BashNode Command()
    {
        Deeper();
        var command = Undivided();
        _depth--;
        return command;
    }

    private BashNode Undivided()
    {
        Blank();
        if (AtEnd)
            throw Fault("a command is missing");
        if (Now == '(')
        {
            if (At("((") && TryArithmetic(2) is { } sum)
                return Redirected(redirects => new BashGroup(new BashTest([sum]), false, redirects));
            Step();
            var body = List();
            Expect(')');
            return Redirected(redirects => new BashGroup(body, true, redirects));
        }

        switch (PeekWord())
        {
            case "{":
                Step();
                var group = List();
                Keyword("}");
                return Redirected(redirects => new BashGroup(group, false, redirects));
            case "if":
                return If();
            case "while" or "until":
                _at += 5;
                var condition = List();
                Keyword("do");
                var loop = List();
                Keyword("done");
                return Redirected(redirects => new BashWhile(condition, loop, redirects));
            case "for" or "select":
                return For();
            case "case":
                return Case();
            case "[[":
                return Test();
            case "function":
                _at += "function".Length;
                Blank();
                var name = Word().Bare ?? throw Fault("a function's name is missing");
                Blank();
                if (!AtEnd && Now == '(')
                {
                    Step();
                    Blank();
                    Expect(')');
                }

                Gap();
                return new BashFunction(name, Command());
            default:
                return Simple();
        }
    }

    private BashNode If()
    {
        _at += 2;
        var first = List();
        Keyword("then");
        var branches = new List<BashNode> { List() };
        while (PeekWord() == "elif")
        {
            _at += 4;
            var condition = List();
            Keyword("then");
            branches.Add(new BashSequence([condition, List()]));
        }

        if (PeekWord() == "else")
        {
            _at += 4;
            branches.Add(List());
        }

        Keyword("fi");
        return Redirected(redirects => new BashBranches(first, branches, redirects));
    }

    private BashNode For()
    {
        _at += PeekWord()!.Length;
        Blank();
        if (At("(("))
        {
            var counts = TryArithmetic(2) ?? throw Fault("the loop's counting does not end");
            Gap();
            if (!AtEnd && Now == ';')
                Step();
            Gap();
            Keyword("do");
            var counted = List();
            Keyword("done");
            return Redirected(redirects => new BashWhile(new BashTest([counts]), counted, redirects));
        }

        var name = Word().Bare ?? throw Fault("the loop's name is missing");
        Gap();
        List<BashWord>? words = null;
        if (PeekWord() == "in")
        {
            _at += 2;
            words = [];
            for (Blank(); !AtEnd && Now is not ('\n' or ';'); Blank())
                words.Add(Word());
        }

        Gap();
        if (!AtEnd && Now == ';')
            Step();
        Gap();
        Keyword("do");
        var body = List();
        Keyword("done");
        return Redirected(redirects => new BashFor(name, words, body, redirects));
    }

    private BashNode Case()
    {
        _at += 4;
        Blank();
        var subject = Word();
        Gap();
        Keyword("in");
        var branches = new List<BashNode>();
        for (Gap(); PeekWord() != "esac"; Gap())
        {
            if (AtEnd)
                throw Fault("the case does not end");
            if (Now == '(')
                Step();
            for (Blank(); !AtEnd && Now != ')'; Blank())
            {
                if (Now == '|')
                    Step();
                else
                    Word();
            }

            Expect(')');
            branches.Add(List());
            if (!AtEnd && Now == ';')
                _at += At(";;&") ? 3 : 2;
        }

        Keyword("esac");
        return Redirected(redirects => new BashBranches(new BashTest([subject]), branches, redirects));
    }

    private BashNode Test()
    {
        _at += 2;
        var words = new List<BashWord>();
        while (true)
        {
            Gap();
            if (AtEnd)
                throw Fault("the test does not end");
            if (PeekWord() == "]]")
                break;
            if (Now is '(' or ')' or '<' or '>' or '&' or '|' or ';')
                Step();
            else
                words.Add(Word());
        }

        _at += 2;
        return Redirected(redirects => new BashGroup(new BashTest(words), false, redirects));
    }

    private BashNode Simple()
    {
        var assignments = new List<BashAssignment>();
        var words = new List<BashWord>();
        var redirects = new List<BashRedirect>();
        while (true)
        {
            Blank();
            if (AtEnd || Now is '\n' or ';' or ')' or '|' || (Now == '&' && Next != '>'))
                break;
            if (Redirect() is { } redirect)
            {
                redirects.Add(redirect);
                continue;
            }

            if (Now == '(')
            {
                // "name () command" is a function; an open parenthesis anywhere else is a fault.
                if (words is not [{ Bare: { } name }] || assignments.Count > 0)
                    // Unless bash was told of the patterns that have one.
                    throw _text.Contains("extglob", StringComparison.Ordinal) ? Fault("unexpected (") : Stops("unexpected (");
                Step();
                Blank();
                Expect(')');
                Gap();
                return new BashFunction(name, Command());
            }

            if (Assignment(words.Count == 0) is { } assignment)
                assignments.Add(assignment);
            else
                words.Add(Word());
        }

        return assignments.Count + words.Count + redirects.Count > 0
            ? new BashCommand(assignments, words, redirects)
            : throw Fault(AtEnd ? "a command is missing" : $"unexpected {Now}");
    }

    // NAME=value and NAME+=value before a command, and NAME=( ) anywhere, which "declare" and its like take as an argument.
    private BashAssignment? Assignment(bool first)
    {
        var end = _at;
        if (!(char.IsAsciiLetter(_text[end]) || _text[end] == '_'))
            return null;
        while (end < _text.Length && (char.IsAsciiLetterOrDigit(_text[end]) || _text[end] == '_'))
            end++;
        var name = _text[_at..end];
        if (end < _text.Length && _text[end] == '[' && _text.IndexOf(']', end) is > 0 and var closes && first)
            end = closes + 1;
        var adds = end + 1 < _text.Length && _text[end] == '+' && _text[end + 1] == '=';
        if (adds)
            end++;
        if (end >= _text.Length || _text[end] != '=')
            return null;
        end++;
        if (end < _text.Length && _text[end] == '(')
        {
            _at = end + 1;
            var items = new List<BashWord>();
            for (Gap(); !AtEnd && Now != ')'; Gap())
                items.Add(Word());
            Expect(')');
            return new BashAssignment(name, null, items, adds);
        }

        if (!first)
            return null;
        _at = end;
        return new BashAssignment(name, Ended ? new BashWord([]) : Word(value: true), [], adds);
    }

    private List<BashRedirect> Redirects()
    {
        var redirects = new List<BashRedirect>();
        while (true)
        {
            Blank();
            if (AtEnd || Redirect() is not { } redirect)
                return redirects;
            redirects.Add(redirect);
        }
    }

    private T Redirected<T>(Func<IReadOnlyList<BashRedirect>, T> made) => made(Redirects());

    private BashRedirect? Redirect()
    {
        var from = _at;
        if (Now == '{' && _text.IndexOf('}', _at) is > 0 and var close && close + 1 < _text.Length && _text[close + 1] is '<' or '>'
            && _text[(_at + 1)..close].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            _at = close + 1;
        while (!AtEnd && char.IsAsciiDigit(Now))
            Step();
        if (AtEnd || !(Now is '<' or '>' || At("&>")) || At("<(") || At(">("))
        {
            _at = from;
            return null;
        }

        var stream = _text[from.._at];
        var kind = new[] { "&>>", "&>", "<<<", "<<-", "<<", "<&", "<>", ">>", ">&", ">|", "<", ">" }.First(At);
        _at += kind.Length;
        Blank();
        if (AtEnd || Now is '\n' or ';' or '|' or ')')
            throw Fault("a redirection leads nowhere");
        if (kind is not ("<<" or "<<-"))
            return new BashRedirect(stream + kind, Word());

        var start = _at;
        Word();
        var end = _text[start.._at];
        var redirect = new BashRedirect(stream + "<<", null);
        _documents.Add((redirect, end.Replace("'", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal).Replace("\\", "", StringComparison.Ordinal),
            end.AsSpan().IndexOfAny('\'', '"', '\\') >= 0, kind == "<<-"));
        return redirect;
    }

    // The documents whose lines begin here, after the line that names them.
    private void Documents()
    {
        foreach (var (redirect, end, literal, tabs) in _documents)
        {
            var body = new StringBuilder();
            while (_at < _text.Length)
            {
                var stop = _text.IndexOf('\n', _at) is >= 0 and var found ? found : _text.Length;
                var line = _text[_at..stop];
                _at = Math.Min(stop + 1, _text.Length);
                if (tabs)
                    line = line.TrimStart('\t');
                if (line == end)
                    break;
                body.Append(line).Append('\n');
            }

            redirect.Body = literal ? new BashWord([new BashText(body.ToString(), true)]) : new BashParser(body.ToString(), _depth).Quoted('\0');
        }

        _documents.Clear();
    }

    // ---- words --------------------------------------------------------------------------------

    private BashWord Word(bool value = false)
    {
        var parts = new List<BashPart>();
        var text = new StringBuilder();
        void Flush()
        {
            if (text.Length > 0)
                parts.Add(new BashText(text.ToString(), false));
            text.Clear();
        }

        while (!Ended || At("<(") || At(">("))
        {
            var c = Now;
            if (c is '<' or '>')
            {
                Flush();
                _at += 2;
                var script = List();
                Expect(')');
                parts.Add(new BashProcess(script, c == '<'));
            }
            else if (c == '~' && parts.Count == 0 && (text.Length == 0 || (value && text[^1] == ':')))
            {
                var end = _at + 1;
                while (end < _text.Length && (char.IsAsciiLetterOrDigit(_text[end]) || _text[end] is '_' or '-' or '+' or '.'))
                    end++;
                if (end < _text.Length && _text[end] is not ('/' or ':' or ' ' or '\t' or '\n' or ';' or '&' or '|' or ')' or '<' or '>'))
                {
                    text.Append(c);
                    Step();
                    continue;
                }

                Flush();
                parts.Add(new BashTilde(_text[(_at + 1)..end]));
                _at = end;
            }
            else if (c is '\\' or '\'' or '"' or '$' or '`')
            {
                Flush();
                parts.AddRange(Special(quoted: false));
            }
            else
            {
                text.Append(BashMarks.Of(c));
                Step();
            }
        }

        Flush();
        return parts.Count > 0 ? new BashWord(parts) : throw Fault(AtEnd ? "a word is missing" : $"unexpected {Now}");
    }

    // What a character of its own meaning begins: an escape, a quote, or a value put in its place.
    private IEnumerable<BashPart> Special(bool quoted)
    {
        var c = Now;
        Step();
        switch (c)
        {
            case '\\':
                if (AtEnd)
                    return [new BashText("\\", true)];
                var escaped = Now;
                Step();
                return escaped == '\n' ? [] : [new BashText(escaped.ToString(), true)];
            case '\'':
                var close = _text.IndexOf('\'', _at);
                if (close < 0)
                    throw Stops("a quote does not end");
                var literal = _text[_at..close];
                _at = close + 1;
                return [new BashText(literal, true)];
            case '"':
                return Quoted('"').Parts is { Count: > 0 } inside ? inside : [new BashText("", true)];
            case '`':
                var end = _at;
                while (end < _text.Length && _text[end] != '`')
                    end += _text[end] == '\\' ? 2 : 1;
                if (end >= _text.Length)
                    throw Fault("a backquote does not end");
                var script = _text[_at..end].Replace("\\`", "`", StringComparison.Ordinal).Replace("\\$", "$", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
                _at = end + 1;
                var nested = new BashParser(script, _depth + 1);
                var all = nested.List();
                return nested.AtEnd ? [new BashSubstitution(all, quoted)] : throw Fault("a backquote's command cannot be read");
            default:
                return [Dollar(quoted)];
        }
    }

    private BashPart Dollar(bool quoted)
    {
        if (AtEnd)
            return new BashText("$", quoted);
        if (Now == '(')
        {
            if (Next == '(' && TryArithmetic(2) is { } sum)
                return new BashArithmetic(sum, quoted);
            Step();
            var script = List();
            Expect(')');
            return new BashSubstitution(script, quoted);
        }

        if (Now == '[' && _text.IndexOf(']', _at) is > 0 and var old && !quoted)
        {
            var inside = _text[(_at + 1)..old];
            _at = old + 1;
            return new BashArithmetic(new BashParser(inside, _depth).Quoted('\0'), quoted);
        }

        if (Now == '{')
            return Braced(quoted);
        if (!quoted && Now == '\'')
        {
            Step();
            return new BashText(AnsiQuoted(), true);
        }

        // $"…" is text a program may show in another language; only one with nothing put in its place is known.
        if (!quoted && Now == '"')
        {
            Step();
            return Quoted('"').Parts switch
            {
                [] => new BashText("", true),
                [BashText only] => only,
                _ => new BashText(BashMarks.Unknown.ToString(), true),
            };
        }

        if (char.IsAsciiLetter(Now) || Now == '_')
        {
            var from = _at;
            while (!AtEnd && (char.IsAsciiLetterOrDigit(Now) || Now == '_'))
                Step();
            return new BashVariable(_text[from.._at], "", null, quoted);
        }

        if (char.IsAsciiDigit(Now) || Now is '@' or '*' or '#' or '?' or '$' or '!' or '-')
        {
            var name = Now.ToString();
            Step();
            return new BashVariable(name, "", null, quoted);
        }

        return new BashText("$", quoted);
    }

    private BashVariable Braced(bool quoted)
    {
        Deeper();
        Step();
        var prefix = !AtEnd && Now is '#' or '!' && Next != '}' ? Now.ToString() : "";
        _at += prefix.Length;
        var from = _at;
        while (!AtEnd && (char.IsAsciiLetterOrDigit(Now) || Now == '_'))
            Step();
        if (_at == from && !AtEnd && Now is '@' or '*' or '#' or '?' or '$' or '!' or '-')
            Step();
        var name = _text[from.._at];
        if (name.Length == 0)
            throw Fault("a variable's name is missing");
        var kind = new StringBuilder(prefix);
        while (!AtEnd && Now is '[')
        {
            // An array's part; which one it is does not matter, since the whole of an array is taken as unknown.
            while (!AtEnd && Now != ']')
                Step();
            Expect(']');
            kind.Append('[');
        }

        if (!AtEnd && Now is var one && ":-=?+%#/^,@".Contains(one, StringComparison.Ordinal))
        {
            kind.Append(one);
            Step();
            if (!AtEnd && (one == ':' ? Now is '-' or '=' or '?' or '+' : Now == one && one is '%' or '#' or '/' or '^' or ','))
            {
                kind.Append(Now);
                Step();
            }
        }

        var operand = Quoted('}', quoted);
        _depth--;
        return new BashVariable(name, kind.ToString(), operand, quoted);
    }

    // Text up to end, or to the end of all of it for '\0', in which only $, ` and \ act, as between double quotes. The braces of
    // a variable take quotes too, where they do not stand between double quotes themselves.
    private BashWord Quoted(char end, bool within = true)
    {
        var parts = new List<BashPart>();
        var text = new StringBuilder();
        void Flush()
        {
            if (text.Length > 0)
                parts.Add(new BashText(text.ToString(), true));
            text.Clear();
        }

        while (true)
        {
            if (AtEnd)
            {
                if (end != '\0')
                    throw end == '"' ? Stops("a quote does not end") : Fault("a brace does not end");
                Flush();
                return new BashWord(parts);
            }

            var c = Now;
            if (c == end)
            {
                Step();
                Flush();
                return new BashWord(parts);
            }

            if (c == '\\' && Next is '$' or '`' or '\\' or '\n' || (c == '\\' && Next == '"' && end != '\0') || (c == '\\' && Next == '}' && end == '}'))
            {
                Step();
                if (Now != '\n')
                    text.Append(Now);
                Step();
            }
            else if (c is '$' or '`' || (end == '}' && (c == '"' || (c == '\'' && !within))))
            {
                Flush();
                parts.AddRange(Special(quoted: true));
            }
            else
            {
                text.Append(c);
                Step();
            }
        }
    }

    private string AnsiQuoted()
    {
        var text = new StringBuilder();
        while (!AtEnd && Now != '\'')
        {
            if (Now != '\\' || Next == '\0')
            {
                text.Append(Now);
                Step();
                continue;
            }

            Step();
            var c = Now;
            Step();
            string Digits(int most, Func<char, bool> are)
            {
                var from = _at;
                while (!AtEnd && _at - from < most && are(Now))
                    Step();
                return _text[from.._at];
            }

            int? code = c switch
            {
                'x' => Digits(2, char.IsAsciiHexDigit) is { Length: > 0 } hex ? int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null,
                'u' => Digits(4, char.IsAsciiHexDigit) is { Length: > 0 } hex ? int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null,
                >= '0' and <= '7' => Convert.ToInt32(c + Digits(2, d => d is >= '0' and <= '7'), 8),
                _ => null,
            };
            text.Append(code is { } known ? ((char)known).ToString() : c switch
            {
                'n' => "\n",
                't' => "\t",
                'r' => "\r",
                'a' or 'b' or 'e' or 'E' or 'f' or 'v' => " ",
                '\\' or '\'' or '"' or '?' => c.ToString(),
                _ => "\\" + c,
            });
        }

        Expect('\'');
        return text.ToString();
    }

    // "((" up to its "))"; null when the parentheses are two groups of commands and no sum.
    private BashWord? TryArithmetic(int opening)
    {
        var open = 0;
        for (var i = _at + opening; i < _text.Length; i++)
        {
            if (_text[i] == '(')
            {
                open++;
            }
            else if (_text[i] == ')')
            {
                if (open-- > 0)
                    continue;
                if (i + 1 >= _text.Length || _text[i + 1] != ')')
                    return null;
                var inside = _text[(_at + opening)..i];
                _at = i + 2;
                return new BashParser(inside, _depth).Quoted('\0');
            }
        }

        return null;
    }

    // ---- characters ---------------------------------------------------------------------------

    private void Deeper()
    {
        if (++_depth > MostNested)
            throw Fault("nested too deeply");
    }

    private bool AtEnd => _at >= _text.Length;

    private char Now => _text[_at];

    private char Next => _at + 1 < _text.Length ? _text[_at + 1] : '\0';

    // Whether a word ends here.
    private bool Ended => AtEnd || Now is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>';

    private bool At(string text) => string.CompareOrdinal(_text, _at, text, 0, text.Length) == 0;

    private void Step()
    {
        if (_text[_at++] == '\n' && _documents.Count > 0)
            Documents();
    }

    // The word that stands here as it is written, by which a keyword is known; null for one with anything but plain characters.
    private string? PeekWord()
    {
        var end = _at;
        while (end < _text.Length && _text[end] is not (' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>'))
        {
            if (_text[end] is '\\' or '\'' or '"' or '$' or '`')
                return null;
            end++;
        }

        return end > _at ? _text[_at..end] : null;
    }

    private void Keyword(string word)
    {
        Gap();
        if (PeekWord() != word)
            throw Fault($"{word} is missing");
        _at += word.Length;
    }

    private void Expect(char c)
    {
        Gap();
        if (AtEnd || Now != c)
            throw Fault($"{c} is missing");
        Step();
    }

    // Spaces and a remark, on this line and, after a backslash, the next.
    private void Blank()
    {
        while (!AtEnd)
        {
            if (Now is ' ' or '\t')
                _at++;
            else if (Now == '\\' && Next == '\n')
                _at += 2;
            else if (Now == '#' && (_at == 0 || _text[_at - 1] is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')'))
                _at = _text.IndexOf('\n', _at) is >= 0 and var end ? end : _text.Length;
            else
                return;
        }
    }

    // Blanks and new lines.
    private void Gap()
    {
        for (Blank(); !AtEnd && Now == '\n'; Blank())
            Step();
    }

    private BashSyntaxException Fault(string what) => new($"{what} (at {_at})");

    private BashSyntaxException Stops(string what) => new($"{what} (at {_at})", this);
}
