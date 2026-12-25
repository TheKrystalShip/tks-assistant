using System.Globalization;
using System.Runtime.CompilerServices;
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
    // Whether a document's last line was not found, so that all behind it was taken for its text.
    private bool _unended;

    // Whether the patterns that have parentheses are read, "!(a|b)": bash knows them once it is told to, and always in "[[ ]]".
    private bool _patterns;

    private BashParser(string text, int depth, bool patterns)
    {
        _text = text;
        _depth = depth;
        _patterns = patterns || text.Contains("extglob", StringComparison.Ordinal);
    }

    /// <summary>
    /// The commands of <paramref name="text"/>. Where it cannot be read to its end, the commands before that point and
    /// <see cref="BashUnread"/> for the rest: bash may read it differently, and run what stands there.
    /// </summary>
    public static BashNode Parse(string text)
    {
        var parser = new BashParser(text.Replace("\r\n", "\n", StringComparison.Ordinal), 0, false);
        try
        {
            var all = parser.List();
            if (parser.Whole)
                return all;
        }
        catch (BashSyntaxException)
        {
            // What was read before it is kept.
        }

        return new BashSequence([.. parser._read, new BashUnread()]);
    }

    /// <summary>A text as bash reads it between <c>$'</c> and <c>'</c>, and as <c>printf</c> and <c>echo -e</c> do: <c>\n</c>, <c>\x41</c>.</summary>
    public static string Unescaped(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
            return text;
        var parser = new BashParser(text, 0, false);
        return parser.Escapes('\0');
    }

    private bool Whole => AtEnd && !_unended;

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
            {
                // It runs apart, so what it does to its own folder and variables is nothing to what follows.
                commands[^1] = new BashGroup(commands[^1], true, []);
                Step();
            }
            else if (Now != ')' && !At(";;") && !At(";&") && !Ends.Contains(PeekWord()))
                throw Fault($"unexpected {Now}");
        }

        _depth--;
        return commands is [var only] ? only : new BashSequence(commands);
    }

    private BashNode AndOr()
    {
        var first = Pipeline();
        var then = new List<(bool Otherwise, BashNode Command)>();
        while (true)
        {
            Blank();
            var otherwise = At("||");
            if (!otherwise && !At("&&"))
                return then.Count == 0 ? first : new BashChain(first, then);
            _at += 2;
            Gap();
            then.Add((otherwise, Pipeline()));
        }
    }

    private BashNode Pipeline()
    {
        Blank();
        var (apart, not) = (false, false);
        while (PeekWord() is "!" or "time" or "coproc" && PeekWord() is { } word)
        {
            apart |= word == "coproc";
            not ^= word == "!";
            // "time -p" times what follows as "time" does; the word alone is the command of that name.
            _at += word.Length;
            Blank();
            if (word == "time" && PeekWord() == "-p")
            {
                _at += 2;
                Blank();
            }

            // "coproc NAME { … }": a name stands only before a command that has a structure of its own.
            else if (word == "coproc" && PeekWord() is { } name && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                var before = _at;
                _at += name.Length;
                Blank();
                if (AtEnd || !(Now == '(' || PeekWord() is "{" or "if" or "while" or "until" or "for" or "case" or "select" or "[["))
                    _at = before;
            }

            if (AtEnd || Now is '\n' or ';' or '|' or ')')
                return new BashSequence([]);
        }

        var stages = new List<BashNode> { Command() };
        while (true)
        {
            Blank();
            if (AtEnd || Now != '|' || Next == '|')
            {
                BashNode whole = stages is [var only] ? only : new BashPipeline(stages);
                whole = not ? new BashNot(whole) : whole;
                return apart ? new BashGroup(whole, true, []) : whole;
            }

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
                return Redirected(redirects => new BashGroup(new BashTest([sum], Counts: true), false, redirects));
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
                var until = PeekWord() == "until";
                _at += 5;
                var condition = List();
                Keyword("do");
                var loop = List();
                Keyword("done");
                return Redirected(redirects => new BashWhile(condition, until, loop, redirects));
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

        var whole = PeekWord() == "else";
        if (whole)
        {
            _at += 4;
            branches.Add(List());
        }

        Keyword("fi");
        return Redirected(redirects => new BashBranches(first, branches, whole, redirects));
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
            var counted = Body();
            return Redirected(redirects => new BashWhile(new BashTest([counts], Counts: true), false, counted, redirects));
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
        var body = Body();
        return Redirected(redirects => new BashFor(name, words, body, redirects));
    }

    // What a "for" repeats, between "do" and "done" or in braces.
    private BashNode Body()
    {
        Gap();
        var braces = PeekWord() == "{";
        Keyword(braces ? "{" : "do");
        var body = List();
        Keyword(braces ? "}" : "done");
        return body;
    }

    private BashNode Case()
    {
        _at += 4;
        Blank();
        var subject = Word();
        Gap();
        Keyword("in");
        var branches = new List<BashNode>();
        var patterns = new List<IReadOnlyList<BashWord>>();
        var (whole, on) = (false, false);
        var through = new List<int>();
        for (Gap(); PeekWord() != "esac"; Gap())
        {
            if (AtEnd)
                throw Fault("the case does not end");
            if (Now == '(')
                Step();
            var choices = new List<BashWord>();
            for (Blank(); !AtEnd && Now != ')'; Blank())
            {
                if (Now == '|')
                    Step();
                else
                    choices.Add(Word());
            }

            Expect(')');
            whole |= choices.Exists(c => c.Bare is [BashMarks.Star]);
            patterns.Add(choices);
            branches.Add(List());
            // With ";&" the next branch runs as well, with ";;&" the patterns behind it are tried too.
            if (At(";&"))
                through.Add(branches.Count - 1);
            on |= At(";;&");
            if (!AtEnd && Now == ';')
                _at += At(";;&") ? 3 : 2;
        }

        Keyword("esac");
        foreach (var i in Enumerable.Reverse(through).Where(i => i + 1 < branches.Count))
            branches[i] = new BashSequence([branches[i], branches[i + 1]]);
        return Redirected(redirects => new BashBranches(new BashTest([subject]), branches, whole, redirects, IsCase: true, on ? null : patterns));
    }

    private BashNode Test()
    {
        _at += 2;
        var words = new List<BashWord>();
        var patterns = _patterns;
        _patterns = true;
        while (true)
        {
            Gap();
            if (AtEnd)
                throw Fault("the test does not end");
            if (PeekWord() == "]]")
                break;
            if (At("&&") || At("||"))
            {
                words.Add(new BashWord([new BashText(_text[_at..(_at + 2)], false)]));
                _at += 2;
            }
            else if (Now is '(' or ')' or '<' or '>' or '&' or '|' or ';')
            {
                Step();
            }
            else
            {
                words.Add(Word());
            }
        }

        _at += 2;
        _patterns = patterns;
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
                    throw Fault("unexpected (");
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
        var from = _at;
        BashWord? index = null;
        if (first && end < _text.Length && _text[end] == '[' && _text.IndexOf(']', end) > 0)
        {
            _at = end + 1;
            index = Quoted(']');
            (end, _at) = (_at, from);
        }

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
            // What stands right behind belongs to the word, a "#" too.
            if (!Ended)
                items.Add(Word());
            return new BashAssignment(name, null, items, adds, index);
        }

        if (!first)
            return null;
        _at = end;
        return new BashAssignment(name, Ended ? new BashWord([]) : Word(value: true), [], adds, index);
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

        // The line that ends the document is the word without its quotes. Nothing is put in the place of a variable in it.
        var start = _at;
        var end = Word();
        var written = _text[start.._at];
        var redirect = new BashRedirect(stream + "<<", null);
        _documents.Add((redirect, end.Parts.All(p => p is BashText) ? BashMarks.Written(string.Concat(end.Parts.OfType<BashText>().Select(p => p.Text))) : written,
            written.AsSpan().IndexOfAny('\'', '"', '\\') >= 0, kind == "<<-"));
        return redirect;
    }

    // The documents whose lines begin here, after the line that names them.
    private void Documents()
    {
        foreach (var (redirect, end, literal, tabs) in _documents)
        {
            var body = new StringBuilder();
            var ended = false;
            while (_at < _text.Length)
            {
                var stop = _text.IndexOf('\n', _at) is >= 0 and var found ? found : _text.Length;
                var line = _text[_at..stop];
                _at = Math.Min(stop + 1, _text.Length);
                if (tabs)
                    line = line.TrimStart('\t');
                if (ended = line == end)
                    break;
                body.Append(line).Append('\n');
            }

            _unended |= !ended;
            redirect.Body = literal ? new BashWord([new BashText(body.ToString(), true)]) : Within(body.ToString());
        }

        _documents.Clear();
    }

    // Text of its own within this one, in which only $, ` and \ act.
    private BashWord Within(string text)
    {
        var parser = new BashParser(text, _depth, _patterns);
        var word = parser.Quoted('\0');
        _unended |= parser._unended;
        return word;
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

        // The patterns that have parentheses, "!(a|b)", which stand open here.
        var groups = new Stack<char>();
        while (groups.Count > 0 || !Ended || At("<(") || At(">("))
        {
            if (AtEnd)
                throw Fault("a pattern does not end");
            var c = Now;
            if (_patterns && c is '?' or '*' or '+' or '@' or '!' && Next == '(')
            {
                // As braces that are chosen from: "@(a|b)" is "a" and "b". What "!(a)" meets is all but one.
                Deeper();
                groups.Push(c);
                if (c == '!')
                    text.Append(BashMarks.Star);
                text.Append(BashMarks.Open).Append(BashMarks.Group);
                if (c is '?' or '*' or '!')
                    text.Append(BashMarks.Comma);
                _at += 2;
            }
            else if (groups.Count > 0 && c is '(' or '|' or ')')
            {
                if (c == '(')
                    groups.Push(c);
                var closed = c == ')' ? groups.Pop() : c;
                text.Append(c == '|' ? BashMarks.Comma : closed == '(' ? c : BashMarks.Close);
                if (closed is '*' or '+')
                    text.Append(BashMarks.Star);
                if (c == ')' && closed != '(')
                    _depth--;
                Step();
            }
            else if (c is '<' or '>' && Next == '(')
            {
                Flush();
                _at += 2;
                var script = List();
                Expect(')');
                parts.Add(new BashProcess(script, c == '<'));
            }
            else if (c == '~' && parts.Count == 0 && (text.Length == 0 || (value ? text[^1] == ':' : Names(text))))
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

    // Whether a word so far is "NAME=", or goes on behind a ":" in what such a name is given: bash puts a home in the place of the
    // "~" there, whatever command the word is for.
    private static bool Names(StringBuilder text)
    {
        var word = text.ToString();
        var equals = word.IndexOf('=', StringComparison.Ordinal);
        return equals > 0 && (equals == word.Length - 1 || word[^1] == ':')
            && !char.IsAsciiDigit(word[0]) && word.AsSpan(0, equals).TrimEnd('+').IndexOfAnyExcept(NameCharacters) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> NameCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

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
                    throw Fault("a quote does not end");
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
                var script = Backquoted(_text[_at..end], quoted);
                _at = end + 1;
                var nested = new BashParser(script, _depth + 1, _patterns);
                var all = nested.List();
                return nested.Whole ? [new BashSubstitution(all, quoted)] : throw Fault("a backquote's command cannot be read");
            default:
                return [Dollar(quoted)];
        }
    }

    // What stands between backquotes as the script it is: a backslash before one of these is only there for the backquotes.
    private static string Backquoted(string text, bool quoted)
    {
        var script = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && (text[i + 1] is '`' or '$' or '\\' || (quoted && text[i + 1] == '"')))
                i++;
            script.Append(text[i]);
        }

        return script.ToString();
    }

    private BashPart Dollar(bool quoted)
    {
        Deeper();
        var part = Valued(quoted);
        _depth--;
        return part;
    }

    private BashPart Valued(bool quoted)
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
            return new BashArithmetic(Within(inside), quoted);
        }

        if (Now == '{')
            return Braced(quoted);
        if (!quoted && Now == '\'')
        {
            Step();
            return AnsiQuoted();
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
        BashWord? index = null;
        if (!AtEnd && Now is '[')
        {
            // Which part of an array it is does not matter, but what is put in that place may run a command.
            Step();
            index = Quoted(']');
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

        return new BashVariable(name, kind.ToString(), Operand(quoted, kind.ToString().TrimStart(':', '#', '!', '[') is "-" or "=" or "+" or "?"), quoted, index);
    }

    // What stands in the braces of a variable behind its name, up to their end. Quotes and backslashes act there even between
    // double quotes, so that a brace or a quote behind one ends nothing. They are part of a text that is put in the variable's
    // place there (instead), and of no pattern.
    private BashWord Operand(bool quoted, bool instead)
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
                throw Fault("a brace does not end");
            var c = Now;
            if (c == '}')
            {
                Step();
                Flush();
                return new BashWord(parts);
            }

            if (c == '\\')
            {
                Step();
                if (AtEnd)
                    throw Fault("a brace does not end");
                if (quoted && instead && !(Now is '$' or '`' or '\\' or '"' or '}' or '\n'))
                    text.Append(c);
                if (Now != '\n')
                    text.Append(Now);
                Step();
            }
            else if (c == '\'' && quoted && instead)
            {
                Step();
                var close = _text.IndexOf('\'', _at);
                if (close < 0)
                    throw Fault("a quote does not end");
                Flush();
                parts.AddRange([new BashText("'", true), .. Within(_text[_at..close]).Parts, new BashText("'", true)]);
                _at = close + 1;
            }
            else if (c == '$' && Next == '\'')
            {
                Flush();
                _at += 2;
                parts.Add(AnsiQuoted());
            }
            else if (c == '~' && !quoted && instead && parts.Count == 0 && text.Length == 0 && Next is '/' or '}')
            {
                Step();
                parts.Add(new BashTilde(""));
            }
            else if (c is '$' or '`' or '"' or '\'')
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

    // Text up to end, or to the end of all of it for '\0', in which only $, ` and \ act, as between double quotes.
    private BashWord Quoted(char end)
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
                    throw Fault($"{end} is missing");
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

            if (c == '\\' && (Next is '$' or '`' or '\\' or '\n' || (Next == '"' && end == '"')))
            {
                Step();
                if (Now != '\n')
                    text.Append(Now);
                Step();
            }
            else if (c is '$' or '`')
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

    private BashText AnsiQuoted()
    {
        var text = Escapes('\'');
        Expect('\'');
        return new BashText(text, true);
    }

    // Text up to end, or to the end of all of it for '\0', with each escape as the character it stands for.
    private string Escapes(char end)
    {
        var text = new StringBuilder();
        while (!AtEnd && (end == '\0' || Now != end))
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
                // "echo -e" takes three more digits behind a 0.
                >= '0' and <= '7' => Convert.ToInt32(c + Digits(end == '\0' && c == '0' ? 3 : 2, d => d is >= '0' and <= '7'), 8),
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
                return Within(inside);
            }
        }

        return null;
    }

    // ---- characters ---------------------------------------------------------------------------

    private void Deeper()
    {
        // The second holds where the stack is a small one, whatever a level of this takes of it.
        if (++_depth > MostNested || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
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
}
