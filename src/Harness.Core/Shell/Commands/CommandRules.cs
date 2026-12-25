using System.Text;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>Where a command is to run, which decides what a relative path and a variable of its mean.</summary>
/// <param name="Project">The folder whose content is the person's to work on: a path inside it is no system folder, wherever it lies.</param>
/// <param name="Directory">The folder the command starts in.</param>
/// <param name="Home">The home folder of the account it runs as.</param>
/// <param name="Variable">A variable of the environment it is given; null for one that is not set.</param>
internal sealed record CommandPlace(string Project, string Directory, string Home, Func<string, string?> Variable)
{
    /// <summary>The files earlier commands downloaded.</summary>
    public IReadOnlyCollection<string> Downloaded { get; init; } = [];
}

/// <summary>What a command was read to do.</summary>
/// <param name="Met">The rules it meets, in the order it meets them; none for one that need not ask.</param>
/// <param name="Downloads">The files it leaves that hold what it downloaded.</param>
internal sealed record CommandReading(IReadOnlyList<CommandFinding> Met, IReadOnlyList<string> Downloads);

/// <summary>A rule a command meets.</summary>
/// <param name="Rule">One of <see cref="AlwaysAskRules"/>.</param>
/// <param name="Title">What the command would do, as the person reads it.</param>
/// <param name="Folder">For a push, the folder it is made from; null when that is not known.</param>
internal sealed record CommandFinding(string Rule, string Title, string? Folder = null);

/// <summary>
/// Which of the few commands that always ask the person a bash command holds (<see cref="AlwaysAskRules"/>). It follows the
/// command's structure the way bash runs it: wrappers, pipes, substitutions, loops, functions and scripts given as text, with the
/// folder and the variables each part has. What cannot be known before it runs meets the rule <c>unclear</c>, but only where it
/// decides: which command runs, what a script given as text holds, or what is deleted with all that is in it.
/// </summary>
/// <remarks>
/// The rules for a download that is run, a disk that is written and a folder that is deleted, and the options of the commands
/// that run another (<see cref="Wrappers"/>), are after OpenHands' <c>policy_rails.py</c>, whose notice is in
/// <c>THIRD-PARTY-NOTICES.txt</c>. A script in a file is not opened, and neither is the code of another language or an archive:
/// what is in them passes by.
/// </remarks>
internal sealed partial class CommandRules
{
    private const int MostSteps = 20_000;
    private const int MostNested = 16;
    private const int MostTurns = 64;
    private const int MostText = 256 * 1024;

    private const string Unknown = "\uE000";
    private const string Fetched = "\uE001";
    private const string OfFile = "\uE002";

    private readonly CommandPlace _place;
    private readonly List<CommandFinding> _found = [];
    // What the command itself put in a file, where that matters: what it downloaded, and what a substituted process prints.
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly List<(string Script, Scope Scope)> _atEnd = [];
    private int _steps;
    private int _nested;

    private CommandRules(CommandPlace place) => _place = place;

    /// <summary>Reads <paramref name="command"/>, which is not run.</summary>
    public static CommandReading Of(string command, CommandPlace place)
    {
        var rules = new CommandRules(place);
        foreach (var file in place.Downloaded)
            rules._files[file] = Fetched;
        try
        {
            // A character of the marks' own range has no meaning of its own in a command.
            if (command.AsSpan().IndexOfAnyInRange(BashMarks.Unknown, BashMarks.Close) >= 0)
                rules.Unclear();
            else
                rules.Script(command, new Scope { Directory = place.Directory }, null);
            for (var i = 0; i < rules._atEnd.Count && i < MostTurns; i++)
                rules.Script(rules._atEnd[i].Script, rules._atEnd[i].Scope, null);
        }
        catch (TooMuchException)
        {
            rules.Unclear();
        }

        return new CommandReading(
            [.. rules._found.Distinct()],
            [.. rules._files.Where(f => f.Value == Fetched && !BashMarks.Unsure(f.Key) && !place.Downloaded.Contains(f.Key)).Select(f => f.Key)]);
    }

    private void Found(string rule, string title, string? folder = null) => _found.Add(new CommandFinding(rule, title, folder));

    private void Unclear() => Found(AlwaysAskRules.Unclear, "Run a command that can't be checked");

    private void RunsDownload() => Found(AlwaysAskRules.Download, "Run what it downloads");

    // ---- what a part of the command has -------------------------------------------------------

    private sealed class Scope
    {
        public required string Directory { get; set; }

        public Dictionary<string, string> Variables { get; private init; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<string>> Arrays { get; private init; } = new(StringComparer.Ordinal);

        public Dictionary<string, BashNode> Functions { get; private init; } = new(StringComparer.Ordinal);

        /// <summary>The script's or function's own arguments; null when they are not known.</summary>
        public List<string>? Arguments { get; set; } = [];

        /// <summary>Whether something ran here that may have set any variable.</summary>
        public bool Sourced { get; set; }

        public Scope Copy() => new()
        {
            Directory = Directory,
            Variables = new(Variables, StringComparer.Ordinal),
            Arrays = new(Arrays, StringComparer.Ordinal),
            Functions = new(Functions, StringComparer.Ordinal),
            Arguments = Arguments is null ? null : [.. Arguments],
            Sourced = Sourced,
        };

        /// <summary>Takes in that <paramref name="other"/> may have run or not: what differs is not known. Whether anything did.</summary>
        public bool Join(Scope other)
        {
            var differs = false;
            foreach (var name in Variables.Keys.Union(other.Variables.Keys).ToList())
            {
                if (Variables.TryGetValue(name, out var mine) && other.Variables.TryGetValue(name, out var theirs) && mine == theirs)
                    continue;
                differs |= mine != Unknown;
                Variables[name] = Unknown;
            }

            foreach (var (name, items) in other.Arrays.Where(a => !Arrays.TryGetValue(a.Key, out var mine) || !mine.SequenceEqual(a.Value)).ToList())
            {
                differs |= !Arrays.TryGetValue(name, out var mine) || mine is not [Unknown];
                Arrays[name] = items is [Unknown] ? items : [Unknown];
            }

            foreach (var (name, body) in other.Functions)
                differs |= Functions.TryAdd(name, body);
            if (Directory != other.Directory)
            {
                differs |= Directory != Unknown;
                Directory = Unknown;
            }

            differs |= other.Sourced && !Sourced;
            Sourced |= other.Sourced;
            return differs;
        }
    }

    private sealed class TooMuchException : Exception;

    // ---- the structure ------------------------------------------------------------------------

    // A script given as text. Answers what it prints, as far as that is known.
    private string Script(string text, Scope scope, string? input)
    {
        if (_nested >= MostNested)
        {
            Unclear();
            return Unknown;
        }

        BashNode script;
        try
        {
            script = BashParser.Parse(BashMarks.Written(text));
        }
        catch (BashSyntaxException)
        {
            Unclear();
            return Unknown;
        }

        _nested++;
        var printed = Walk(script, scope, input);
        _nested--;
        return printed;
    }

    // Each node answers what it prints; input is what it reads, null when nothing was given to it.
    private string Walk(BashNode node, Scope scope, string? input)
    {
        if (++_steps > MostSteps)
            throw new TooMuchException();
        switch (node)
        {
            case BashCommand command:
                return Command(command, scope, input);
            case BashSequence sequence:
                var printed = "";
                foreach (var each in sequence.Commands)
                    printed = Both(printed, Walk(each, scope, input));
                return printed;
            case BashOtherwise otherwise:
                var left = Walk(otherwise.Left, scope, input);
                var instead = scope.Copy();
                var right = Walk(otherwise.Right, instead, input);
                scope.Join(instead);
                return Both(left, right);
            case BashPipeline pipeline:
                var passed = input;
                foreach (var stage in pipeline.Stages)
                    passed = Walk(stage, scope.Copy(), passed);
                return passed ?? "";
            case BashGroup group:
                var (given, sink) = Redirected(group.Redirects, scope, input);
                return Sunk(Walk(group.Body, group.Apart ? scope.Copy() : scope, given), sink, scope);
            case BashFor loop:
                return Loop(loop, scope, input);
            case BashWhile loop:
                return Loop(loop, scope, input);
            case BashBranches branches:
                (given, sink) = Redirected(branches.Redirects, scope, input);
                printed = Walk(branches.First, scope, given);
                var ways = new List<Scope>();
                foreach (var branch in branches.Branches)
                {
                    var way = scope.Copy();
                    printed = Both(printed, Walk(branch, way, given));
                    ways.Add(way);
                }

                foreach (var way in ways)
                    scope.Join(way);
                return Sunk(printed, sink, scope);
            case BashFunction function:
                scope.Functions[function.Name] = function.Body;
                return "";
            case BashTest test:
                foreach (var word in test.Words)
                    Fields(word, scope);
                return "";
            default:
                throw new InvalidOperationException($"{node.GetType().Name} is no part of a command.");
        }
    }

    private string Loop(BashFor loop, Scope scope, string? input)
    {
        var values = loop.Words is null ? scope.Arguments ?? [Unknown] : [.. loop.Words.SelectMany(w => Fields(w, scope))];
        if (values.Count > MostTurns)
            values = [Unknown];
        var (given, sink) = Redirected(loop.Redirects, scope, input);
        var printed = "";
        foreach (var value in values)
        {
            scope.Variables[loop.Name] = value;
            printed = Both(printed, Walk(loop.Body, scope, given));
        }

        return Sunk(printed, sink, scope);
    }

    private string Loop(BashWhile loop, Scope scope, string? input)
    {
        var (given, sink) = Redirected(loop.Redirects, scope, input);
        var printed = "";
        // One that reads known lines goes over each, as "find … | while read" does.
        if (given is not null && !BashMarks.Unsure(given) && Reads(loop.Condition) && Lines(given) is { Count: <= MostTurns } lines)
        {
            foreach (var line in lines)
            {
                Walk(loop.Condition, scope, line);
                printed = Both(printed, Walk(loop.Body, scope, null));
            }

            return Sunk(printed, sink, scope);
        }

        // What one turn changes is not known in the next, and what the next makes of that not in the one after.
        for (var turn = 0; turn < 3; turn++)
        {
            var before = scope.Copy();
            Walk(loop.Condition, scope, given);
            printed = Both(printed, Walk(loop.Body, scope, given));
            if (!scope.Join(before))
                break;
        }

        return Sunk(printed, sink, scope);
    }

    private static bool Reads(BashNode node) => node switch
    {
        BashCommand { Words: [{ Bare: "read" }, ..] } => true,
        BashSequence sequence => sequence.Commands.Any(Reads),
        BashOtherwise either => Reads(either.Left) || Reads(either.Right),
        _ => false,
    };

    private string Command(BashCommand command, Scope scope, string? input)
    {
        var fields = command.Words.SelectMany(w => Fields(w, scope)).ToList();
        var (given, sink) = Redirected(command.Redirects, scope, input);
        foreach (var array in command.Assignments.Where(a => a.Value is null))
            scope.Arrays[array.Name] =
                [.. array.Adds && scope.Arrays.TryGetValue(array.Name, out var had) ? had : [], .. array.Items.SelectMany(i => Fields(i, scope))];

        // What is set in front of a command holds for that command alone.
        var held = new List<(string Name, string? Value)>();
        foreach (var set in command.Assignments.Where(a => a.Value is not null))
        {
            var value = ValueOf(set.Value!, scope);
            held.Add((set.Name, scope.Variables.GetValueOrDefault(set.Name)));
            scope.Variables[set.Name] = set.Adds ? Lookup(set.Name, scope) + value : value;
        }

        // "$(< file)" is what the file holds.
        if (fields.Count == 0)
            return Sunk(command.Assignments.Count == 0 && given != input ? given ?? "" : "", sink, scope);

        var printed = Run(fields, scope, given);
        foreach (var (name, value) in held)
        {
            if (value is null)
                scope.Variables.Remove(name);
            else
                scope.Variables[name] = value;
        }

        return Sunk(printed, sink, scope);
    }

    // What a command reads once its redirections are made, and where what it prints goes; null when that is where it stood.
    private (string? Input, string? Sink) Redirected(IReadOnlyList<BashRedirect> redirects, Scope scope, string? input)
    {
        string? sink = null;
        foreach (var redirect in redirects)
        {
            var kind = redirect.Operator.TrimStart("0123456789{}abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_".ToCharArray());
            var stream = redirect.Operator[..^kind.Length];
            if (redirect.Body is { } document)
            {
                input = ValueOf(document, scope);
                continue;
            }

            var target = redirect.Target is null ? "" : string.Join(' ', Fields(redirect.Target, scope));
            switch (kind)
            {
                case "<<":
                case "<&":
                    break;
                case "<<<":
                    input = target + "\n";
                    break;
                case "<":
                    input = ContentOf(target, scope, input);
                    break;
                case ">&" when target.All(c => char.IsAsciiDigit(c) || c == '-'):
                    if (stream is "" or "1" && target != "1")
                        sink = "/dev/stderr";
                    break;
                default:
                    WritesTo(target, scope, decides: false);
                    if (stream is "" or "1")
                        sink = target;
                    break;
            }
        }

        return (input, sink);
    }

    private string Sunk(string printed, string? sink, Scope scope)
    {
        if (sink is null or "/dev/stdout" or "/dev/fd/1")
            return printed;
        Keep(sink, printed, scope);
        return "";
    }

    private void Keep(string file, string text, Scope scope)
    {
        var path = Resolved(file, scope);
        if (path.StartsWith("/dev/", StringComparison.Ordinal))
            return;
        if (text.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            _files[path] = Fetched;
        else
            _files.Remove(path);
    }

    private string ContentOf(string file, Scope scope, string? input) =>
        file is "-" or "/dev/stdin" or "/dev/fd/0" ? input ?? "" : _files.GetValueOrDefault(Resolved(file, scope), OfFile);

    private static string Both(string one, string other) =>
        one.Length == 0 ? other : other.Length == 0 ? one : one.Length + other.Length > MostText ? (one + other).Contains(BashMarks.Fetched, StringComparison.Ordinal) ? Fetched : Unknown : one + other;

    private static List<string> Lines(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    // ---- words --------------------------------------------------------------------------------

    // A word as the arguments bash makes of it.
    private List<string> Fields(BashWord word, Scope scope)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var stands = false;
        void End()
        {
            if (stands || field.Length > 0)
                fields.Add(field.ToString());
            field.Clear();
            stands = false;
        }

        foreach (var part in word.Parts)
        {
            if (part is BashText text)
            {
                field.Append(text.Text);
                stands |= text.Quoted;
            }
            else if (Several(part, scope) is { } several)
            {
                for (var i = 0; i < several.Count; i++)
                {
                    if (i > 0)
                        End();
                    field.Append(several[i]);
                    stands |= part.Quoted;
                }
            }
            else if (part.Quoted || part is BashTilde or BashProcess)
            {
                field.Append(ValueOf(part, scope));
                stands = true;
            }
            else
            {
                // A value outside quotes is split at its blanks, and its pattern characters act.
                foreach (var c in ValueOf(part, scope))
                {
                    if (c is ' ' or '\t' or '\n')
                        End();
                    else
                        field.Append(c is '*' or '?' or '[' ? BashMarks.Of(c) : c);
                }
            }
        }

        End();
        return [.. fields.SelectMany(f => Braces(f, 0))];
    }

    // "$@" and an array are as many words as they hold.
    private static List<string>? Several(BashPart part, Scope scope) => part switch
    {
        BashVariable { Name: "@" or "*", Operator: "" } => scope.Arguments ?? [Unknown],
        BashVariable { Operator: "[" } item when scope.Arrays.TryGetValue(item.Name, out var items) => items,
        _ => null,
    };

    // A word as the one text it is where bash splits nothing: a variable's value, a document.
    private string ValueOf(BashWord word, Scope scope) =>
        string.Concat(word.Parts.Select(p => p is BashText text ? BashMarks.Written(text.Text) : ValueOf(p, scope)));

    private string ValueOf(BashPart part, Scope scope)
    {
        switch (part)
        {
            case BashText text:
                return text.Text;
            case BashTilde tilde:
                return tilde.User switch
                {
                    "" => Lookup("HOME", scope),
                    "+" => scope.Directory,
                    "-" => Unknown,
                    var user => "/home/" + user,
                };
            case BashVariable variable:
                return ValueOf(variable, scope);
            case BashSubstitution substitution:
                return Walk(substitution.Script, scope.Copy(), null).TrimEnd('\n');
            case BashArithmetic sum:
                ValueOf(sum.Inside, scope);
                return "1";
            case BashProcess process:
                var path = $"/dev/fd/{_files.Count + 100}";
                var printed = Walk(process.Script, scope.Copy(), process.Reads ? null : Unknown);
                _files[path] = process.Reads ? printed : "";
                return path;
            default:
                throw new InvalidOperationException($"{part.GetType().Name} is no part of a word.");
        }
    }

    private string ValueOf(BashVariable variable, Scope scope)
    {
        if (variable.Operator is "#" or "#[" && variable.Operand is { Parts.Count: 0 })
            return "1";
        if (variable.Operator.Contains('['))
            return scope.Arrays.TryGetValue(variable.Name, out var items) ? string.Join(' ', items) : Unknown;

        var value = variable.Name is "@" or "*" ? string.Join(' ', scope.Arguments ?? [Unknown]) : Lookup(variable.Name, scope);
        string Operand() => variable.Operand is null ? "" : ValueOf(variable.Operand, scope);
        switch (variable.Operator)
        {
            case "" or ":?" or "?":
                return value;
            case ":-" or "-":
                return value.Length > 0 ? value : Operand();
            case ":=" or "=":
                return value.Length > 0 ? value : scope.Variables[variable.Name] = Operand();
            case ":+" or "+":
                return value.Length > 0 ? Operand() : "";
        }

        if (value.Length == 0 || BashMarks.Unsure(value))
            return value;
        // What is cut off the start or the end, for a fixed text and for all up to or after one; anything else is not followed.
        var pattern = Operand();
        return variable.Operator switch
        {
            "%" or "%%" when !Patterned(pattern) => value.EndsWith(pattern, StringComparison.Ordinal) ? value[..^pattern.Length] : value,
            "#" or "##" when !Patterned(pattern) => value.StartsWith(pattern, StringComparison.Ordinal) ? value[pattern.Length..] : value,
            "%" or "%%" when pattern.Length > 1 && pattern[^1] == '*' && !Patterned(pattern[..^1]) =>
                (variable.Operator == "%" ? value.LastIndexOf(pattern[..^1], StringComparison.Ordinal) : value.IndexOf(pattern[..^1], StringComparison.Ordinal))
                    is >= 0 and var from ? value[..from] : value,
            "#" or "##" when pattern.Length > 1 && pattern[0] == '*' && !Patterned(pattern[1..]) =>
                (variable.Operator == "##" ? value.LastIndexOf(pattern[1..], StringComparison.Ordinal) : value.IndexOf(pattern[1..], StringComparison.Ordinal))
                    is >= 0 and var to ? value[(to + pattern.Length - 1)..] : value,
            _ => Unknown,
        };
    }

    private static bool Patterned(string text) => BashMarks.Unsure(text) || text.AsSpan().IndexOfAny('*', '?', '[') >= 0;

    private string Lookup(string name, Scope scope)
    {
        if (name.Length == 1 && !char.IsAsciiLetter(name[0]) && name != "_")
        {
            if (!char.IsAsciiDigit(name[0]))
                return "1";
            var index = name[0] - '0';
            return index == 0 ? "bash" : scope.Arguments is null ? Unknown : index <= scope.Arguments.Count ? scope.Arguments[index - 1] : "";
        }

        if (scope.Variables.TryGetValue(name, out var value))
            return value;
        return name switch
        {
            "PWD" => scope.Directory,
            "HOME" => _place.Home,
            "RANDOM" or "SECONDS" or "LINENO" or "UID" or "EUID" or "PPID" or "BASHPID" => "1",
            "OLDPWD" or "REPLY" or "_" or "BASH_SOURCE" or "FUNCNAME" or "PIPESTATUS" => Unknown,
            _ => scope.Sourced || scope.Arrays.ContainsKey(name) ? Unknown : _place.Variable(name) ?? "",
        };
    }

    // "a{b,c}" is "ab" and "ac"; braces with nothing to choose from are the characters they are.
    private static IEnumerable<string> Braces(string field, int from)
    {
        var open = field.IndexOf(BashMarks.Open, from);
        if (open < 0)
            return [Plain(field)];
        var choices = new List<string>();
        var start = open + 1;
        var depth = 0;
        for (var i = open + 1; i < field.Length; i++)
        {
            if (field[i] == BashMarks.Open)
            {
                depth++;
            }
            else if (field[i] == BashMarks.Comma && depth == 0)
            {
                choices.Add(field[start..i]);
                start = i + 1;
            }
            else if (field[i] == BashMarks.Close && depth-- == 0)
            {
                if (choices.Count == 0)
                    break;
                choices.Add(field[start..i]);
                var after = field[(i + 1)..];
                return choices.Count > MostTurns ? [Unknown] : choices.SelectMany(c => Braces(field[..open] + c + after, open)).Take(MostTurns * 4);
            }
        }

        return Braces(field, open + 1);
    }

    private static string Plain(string field) =>
        field.Replace(BashMarks.Open, '{').Replace(BashMarks.Comma, ',').Replace(BashMarks.Close, '}');
}
