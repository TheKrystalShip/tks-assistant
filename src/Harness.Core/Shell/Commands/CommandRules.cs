using System.Runtime.CompilerServices;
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
    /// <summary>The files earlier commands downloaded and none has run since.</summary>
    public IReadOnlyCollection<string> Downloaded { get; init; } = [];
}

/// <summary>What a command was read to do.</summary>
/// <param name="Met">The rules it meets, in the order it meets them; none for one that need not ask.</param>
/// <param name="Downloads">The files it leaves that hold what it downloaded and did not run.</param>
/// <param name="Ran">Those of <see cref="CommandPlace.Downloaded"/> it runs.</param>
internal sealed record CommandReading(IReadOnlyList<CommandFinding> Met, IReadOnlyList<string> Downloads, IReadOnlyList<string> Ran)
{
    /// <summary>The reading of a command of which nothing is known.</summary>
    public static CommandReading Unclear { get; } = new([CommandFinding.Unclear], [], []);
}

/// <summary>A rule a command meets.</summary>
/// <param name="Rule">One of <see cref="AlwaysAskRules"/>.</param>
/// <param name="Title">What the command would do, as the person reads it.</param>
/// <param name="Folder">For a push, the folder it is made from; null when that is not known for certain.</param>
internal sealed record CommandFinding(string Rule, string Title, string? Folder = null)
{
    public static CommandFinding Unclear { get; } = new(AlwaysAskRules.Unclear, "Run a command that can't be checked");
}

/// <summary>
/// Which of the few commands that always ask the person a bash command holds (<see cref="AlwaysAskRules"/>). It follows the
/// command's structure the way bash runs it: wrappers, pipes, substitutions, loops, functions and scripts given as text, with the
/// folder and the variables each part has. What cannot be known before it runs meets the rule <c>unclear</c>, but only where it
/// decides: which command runs, what a script given as text holds, or what is deleted with all that is in it. So does a command
/// that is not read to its end, because its grammar or its size is more than this reads.
/// </summary>
/// <remarks>
/// The rules for a download that is run, a disk that is written and a folder that is deleted, and the options of the commands
/// that run another (<see cref="Wrappers"/>), are after OpenHands' <c>policy_rails.py</c>, whose notice is in
/// <c>THIRD-PARTY-NOTICES.txt</c>. A script in a file is not opened, and neither is the code of another language or an archive:
/// what is in them passes by, and so does what a program of this machine prints to be run, as <c>ssh-agent -s</c> does.
/// </remarks>
internal sealed partial class CommandRules
{
    // What the reading of a command may take: a step for each command, word and value, and one more for every so many characters
    // or names that are copied for it. No command a person would write comes near it.
    private const int MostSteps = 60_000;
    private const int CopiedAStep = 64;
    private const int MostNested = 16;
    private const int MostTurns = 64;
    private const int MostText = 256 * 1024;

    private const string Unknown = "\uE000";
    private const string Fetched = "\uE001";
    private const string OfMachine = "\uE002";

    private readonly CommandPlace _place;
    private readonly List<CommandFinding> _found = [];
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
            if (command.AsSpan().IndexOfAnyInRange(BashMarks.Unknown, BashMarks.Group) >= 0)
                rules.Unclear();
            else
                rules.Script(command, new Scope { Directory = place.Directory }, null);
            for (var i = 0; i < rules._atEnd.Count; i++)
                rules.Script(rules._atEnd[i].Script, rules._atEnd[i].Scope, null);
        }
        catch (TooMuchException)
        {
            rules.Unclear();
        }

        return new CommandReading([.. rules._found.Distinct()], rules.Left(), [.. place.Downloaded.Where(rules._ran.Contains)]);
    }

    private void Found(string rule, string title, string? folder = null) => _found.Add(new CommandFinding(rule, title, folder));

    private void Unclear() => _found.Add(CommandFinding.Unclear);

    // ---- what the reading takes ---------------------------------------------------------------

    // Gives the reading up where it takes too much, or where the stack, which may be a small one, runs out.
    private void Spend(int steps = 1)
    {
        if ((_steps += steps) > MostSteps || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new TooMuchException();
    }

    // A text made of others. One that grows without end, as a value doubled again and again does, is not followed.
    private string Made(string text)
    {
        Spend(1 + (text.Length / CopiedAStep));
        return text.Length <= MostText ? text : text.Contains(BashMarks.Fetched, StringComparison.Ordinal) ? Fetched : Unknown;
    }

    private string Joined(char by, IEnumerable<string> texts)
    {
        var joined = new StringBuilder();
        var first = true;
        foreach (var text in texts)
        {
            if (!first)
                joined.Append(by);
            first = false;
            joined.Append(text);
            if (joined.Length > MostText)
                break;
        }

        return Made(joined.ToString());
    }

    // The text with what in each of its places taken by another.
    private string Put(string text, string what, string by)
    {
        if (!text.Contains(what, StringComparison.Ordinal))
            return text;
        var tooLong = text.Length + (text.AsSpan().Count(what) * (long)by.Length) > MostText;
        return Made(tooLong ? by.Contains(BashMarks.Fetched, StringComparison.Ordinal) ? Fetched : Unknown : text.Replace(what, by, StringComparison.Ordinal));
    }

    private string Both(string one, string other) => one.Length == 0 ? other : other.Length == 0 ? one : Made(one + other);

    // ---- what a part of the command has -------------------------------------------------------

    private sealed class Scope
    {
        public required string Directory { get; set; }

        /// <summary>
        /// Whether what runs here may run in another folder than <see cref="Directory"/>, the likeliest one. A change to a folder
        /// that is named whole ends it.
        /// </summary>
        public bool Unplaced { get; set; }

        /// <summary>Whether this is another machine, or another root, where the same path is another folder.</summary>
        public bool Away { get; set; }

        public Dictionary<string, string> Variables { get; private init; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<string>> Arrays { get; private init; } = new(StringComparer.Ordinal);

        public Dictionary<string, BashNode> Functions { get; private init; } = new(StringComparer.Ordinal);

        /// <summary>The script's or function's own arguments; null when they are not known.</summary>
        public List<string>? Arguments { get; set; } = [];

        /// <summary>What the script calls itself.</summary>
        public string Itself { get; set; } = "bash";

        /// <summary>Whether something ran here that may have set any variable.</summary>
        public bool Sourced { get; set; }

        public int Size => Variables.Count + Arrays.Count + Functions.Count + (Arguments?.Count ?? 0);

        public Scope Copy() => new()
        {
            Directory = Directory,
            Unplaced = Unplaced,
            Away = Away,
            Variables = new(Variables, StringComparer.Ordinal),
            Arrays = new(Arrays, StringComparer.Ordinal),
            Functions = new(Functions, StringComparer.Ordinal),
            Arguments = Arguments is null ? null : [.. Arguments],
            Itself = Itself,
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
            if (Arguments is not null && (other.Arguments is null || !Arguments.SequenceEqual(other.Arguments)))
                (Arguments, differs) = (null, true);
            if (Directory != other.Directory)
            {
                differs |= Directory != Unknown;
                Directory = Unknown;
            }

            differs |= (other.Sourced && !Sourced) || (other.Unplaced && !Unplaced);
            Sourced |= other.Sourced;
            Unplaced |= other.Unplaced;
            return differs;
        }
    }

    private Scope CopyOf(Scope scope)
    {
        Spend(1 + (scope.Size / CopiedAStep));
        return scope.Copy();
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

        text = Made(BashMarks.Written(text));
        _nested++;
        var printed = Walk(BashParser.Parse(text), scope, input);
        _nested--;
        return printed;
    }

    // Each node answers what it prints; input is what it reads, null when nothing was given to it.
    private string Walk(BashNode node, Scope scope, string? input)
    {
        Spend();
        switch (node)
        {
            case BashCommand command:
                return Command(command, scope, input);
            case BashSequence sequence:
                var printed = "";
                foreach (var each in sequence.Commands)
                    printed = Both(printed, Walk(each, scope, input));
                return printed;
            case BashChain chain:
                printed = Walk(chain.First, scope, input);
                foreach (var (otherwise, command) in chain.Then)
                {
                    var instead = otherwise ? CopyOf(scope) : scope;
                    printed = Both(printed, Walk(command, instead, input));
                    if (otherwise)
                        scope.Join(instead);
                }

                return printed;
            case BashUnread:
                Unclear();
                return Unknown;
            case BashPipeline pipeline:
                var passed = input;
                foreach (var stage in pipeline.Stages)
                    passed = Walk(stage, CopyOf(scope), passed);
                return passed ?? "";
            case BashGroup group:
                var (given, sink) = Redirected(group.Redirects, scope, input);
                return Sunk(Walk(group.Body, group.Apart ? CopyOf(scope) : scope, given), sink, scope);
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
                    var way = CopyOf(scope);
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
        // A list of its own: what is repeated may change the arguments it goes over.
        List<string> values = loop.Words is null ? scope.Arguments is { } own ? [.. own] : [Unknown] : [.. loop.Words.SelectMany(w => Fields(w, scope))];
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
            var before = CopyOf(scope);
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
        BashChain chain => Reads(chain.First) || chain.Then.Any(t => Reads(t.Command)),
        _ => false,
    };

    private string Command(BashCommand command, Scope scope, string? input)
    {
        var fields = command.Words.SelectMany(w => Fields(w, scope)).ToList();
        var (given, sink) = Redirected(command.Redirects, scope, input);
        foreach (var index in command.Assignments.Select(a => a.Index).OfType<BashWord>())
            ValueOf(index, scope);
        foreach (var array in command.Assignments.Where(a => a.Value is null))
        {
            List<string> items = [.. array.Adds && scope.Arrays.TryGetValue(array.Name, out var had) ? had : [], .. array.Items.SelectMany(i => Fields(i, scope))];
            Spend(items.Count);
            scope.Arrays[array.Name] = items;
        }

        // What is set in front of a command holds for that command alone.
        var held = new List<(string Name, string? Value)>();
        foreach (var set in command.Assignments.Where(a => a.Value is not null))
        {
            var value = ValueOf(set.Value!, scope);
            if (set.Index is not null)
            {
                scope.Arrays[set.Name] = [.. scope.Arrays.TryGetValue(set.Name, out var had) ? had : [], value];
                Spend(scope.Arrays[set.Name].Count);
                continue;
            }

            held.Add((set.Name, scope.Variables.GetValueOrDefault(set.Name)));
            scope.Variables[set.Name] = set.Adds ? Made(Lookup(set.Name, scope) + value) : value;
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
    private (string? Input, (string File, bool Adds)? Sink) Redirected(IReadOnlyList<BashRedirect> redirects, Scope scope, string? input)
    {
        (string, bool)? sink = null;
        foreach (var redirect in redirects)
        {
            var kind = redirect.Operator.TrimStart("0123456789{}abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_".ToCharArray());
            var stream = redirect.Operator[..^kind.Length];
            if (redirect.Body is { } document)
            {
                input = ValueOf(document, scope);
                continue;
            }

            var target = redirect.Target is null ? "" : Joined(' ', Fields(redirect.Target, scope));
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
                        sink = ("/dev/stderr", false);
                    break;
                default:
                    WritesTo(target, scope, decides: false);
                    if (stream is "" or "1")
                        sink = (target, kind.EndsWith(">>", StringComparison.Ordinal));
                    break;
            }
        }

        return (input, sink);
    }

    private string Sunk(string printed, (string File, bool Adds)? sink, Scope scope)
    {
        if (sink is not { File: not ("/dev/stdout" or "/dev/fd/1") } to)
            return printed;
        Keep(to.File, printed, scope, to.Adds);
        return "";
    }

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
                fields.Add(Made(field.ToString()));
            field.Clear();
            stands = false;
        }

        foreach (var part in word.Parts)
        {
            Spend();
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
        return [.. fields.SelectMany(Braces)];
    }

    // "$@" and an array are as many words as they hold.
    private List<string>? Several(BashPart part, Scope scope)
    {
        if (part is BashVariable { Name: "@" or "*", Operator: "" })
            return scope.Arguments ?? [Unknown];
        if (part is not BashVariable { Operator: "[" } item || !scope.Arrays.TryGetValue(item.Name, out var items))
            return null;
        if (item.Index is not null)
            ValueOf(item.Index, scope);
        return items;
    }

    // A word as the one text it is where bash splits nothing: a variable's value, a document.
    private string ValueOf(BashWord word, Scope scope)
    {
        if (word.Parts is [BashText only])
            return Made(BashMarks.Written(only.Text));
        var value = new StringBuilder();
        foreach (var part in word.Parts)
        {
            value.Append(part is BashText text ? BashMarks.Written(text.Text) : ValueOf(part, scope));
            if (value.Length > MostText)
                break;
        }

        return Made(value.ToString());
    }

    private string ValueOf(BashPart part, Scope scope)
    {
        Spend();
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
                    var user => HomeOf(user),
                };
            case BashVariable variable:
                return ValueOf(variable, scope);
            case BashSubstitution substitution:
                return Walk(substitution.Script, CopyOf(scope), null).TrimEnd('\n');
            case BashArithmetic sum:
                ValueOf(sum.Inside, scope);
                return "1";
            case BashProcess process:
                var path = $"/dev/fd/{100 + _opened++}";
                var printed = Walk(process.Script, CopyOf(scope), process.Reads ? null : Unknown);
                _files[path] = process.Reads ? printed : "";
                return path;
            default:
                throw new InvalidOperationException($"{part.GetType().Name} is no part of a word.");
        }
    }

    private static string HomeOf(string user) => user is "" or "root" ? "/root" : "/home/" + user;

    private string ValueOf(BashVariable variable, Scope scope)
    {
        if (variable.Index is not null)
            ValueOf(variable.Index, scope);
        if (variable.Operator is "#" or "#[" && variable.Operand is { Parts.Count: 0 })
            return "1";
        string Operand() => variable.Operand is null ? "" : ValueOf(variable.Operand, scope);
        if (variable.Operator.Contains('['))
        {
            // What stands behind the brackets is put in the place of an empty part, or is a pattern: either may run a command.
            Operand();
            return scope.Arrays.TryGetValue(variable.Name, out var items) ? Joined(' ', items) : Unknown;
        }

        var value = variable.Name is "@" or "*" ? Joined(' ', scope.Arguments ?? [Unknown]) : Lookup(variable.Name, scope);
        switch (variable.Operator)
        {
            case "":
                return value;
            case ":?" or "?":
                Operand();
                // Where there is nothing, bash ends the command here, so what is read on is read of a value that is something.
                return value.Length > 0 || (variable.Operator == "?" && scope.Variables.ContainsKey(variable.Name)) ? value : "found";
            case ":-" or "-":
                return value.Length > 0 ? value : Operand();
            case ":=" or "=":
                return value.Length > 0 ? value : scope.Variables[variable.Name] = Operand();
            case ":+" or "+":
                return value.Length > 0 ? Operand() : "";
        }

        // What is cut off the start or the end, for a fixed text and for all up to or after one; anything else is not followed.
        var pattern = Operand();
        if (value.Length == 0 || BashMarks.Unsure(value))
            return value;
        var left = variable.Operator switch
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
        // "*.zip" without its ".zip" is the names of some files, and no longer a pattern for all there are.
        var (before, after) = (value.TrimEnd('/').LastIndexOf('/') + 1, left.TrimEnd('/').LastIndexOf('/') + 1);
        return Everything(left[after..].TrimEnd('/')) && !Everything(value[before..].TrimEnd('/')) ? left[..after] + "found" : left;
    }

    private static bool Patterned(string text) => BashMarks.Unsure(text) || text.AsSpan().IndexOfAny('*', '?', '[') >= 0;

    private string Lookup(string name, Scope scope)
    {
        if (name.Length > 0 && char.IsAsciiDigit(name[0]))
            return name == "0" ? scope.Itself
                : scope.Arguments is null ? Unknown
                : int.TryParse(name, out var index) && index <= scope.Arguments.Count ? scope.Arguments[index - 1] : "";
        // "$$", "$?" and their like are numbers.
        if (name.Length == 1 && !char.IsAsciiLetter(name[0]) && name != "_")
            return "1";

        if (scope.Variables.TryGetValue(name, out var value))
            return value;
        return name switch
        {
            "PWD" => scope.Directory,
            "HOME" => _place.Home,
            "RANDOM" or "SECONDS" or "LINENO" or "UID" or "EUID" or "PPID" or "BASHPID" => "1",
            "OLDPWD" or "REPLY" or "_" or "BASH_SOURCE" or "FUNCNAME" or "PIPESTATUS" => Unknown,
            _ => scope.Arrays.TryGetValue(name, out var items) ? items.FirstOrDefault() ?? "" : scope.Sourced ? OfMachine : _place.Variable(name) ?? "",
        };
    }

    // "a{b,c}" is "ab" and "ac"; braces with nothing to choose from are the characters they are.
    private List<string> Braces(string field)
    {
        if (!field.Contains(BashMarks.Open))
            return [field];
        var done = new List<string>();
        var open = new Stack<(string Field, int From)>([(field, 0)]);
        while (open.TryPop(out var next))
        {
            Spend(1 + (next.Field.Length / CopiedAStep));
            if (done.Count + open.Count > MostTurns * 4)
                return [Unknown];
            var (text, from) = next;
            var at = text.IndexOf(BashMarks.Open, from);
            if (at < 0)
                done.Add(Plain(text));
            else if (Choices(text, at) is not { } choice)
                open.Push((text, at + 1));
            else
                foreach (var each in choice.Choices.AsEnumerable().Reverse())
                    open.Push((text[..at] + each + text[choice.After..], at));
        }

        return done;
    }

    // What the braces that open there choose from, and where the text goes on behind them; null for braces that choose nothing.
    private static (List<string> Choices, int After)? Choices(string text, int open)
    {
        var group = open + 1 < text.Length && text[open + 1] == BashMarks.Group;
        var start = open + (group ? 2 : 1);
        var choices = new List<string>();
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == BashMarks.Open)
            {
                depth++;
            }
            else if (text[i] == BashMarks.Comma && depth == 0)
            {
                if (choices.Count > MostTurns)
                    return ([Unknown], text.Length);
                choices.Add(text[start..i]);
                start = i + 1;
            }
            else if (text[i] == BashMarks.Close && depth-- == 0)
            {
                if (choices.Count == 0 && !group)
                    return null;
                choices.Add(text[start..i]);
                return (choices, i + 1);
            }
        }

        return null;
    }

    private static string Plain(string field) =>
        field.Replace(BashMarks.Open, '{').Replace(BashMarks.Comma, ',').Replace(BashMarks.Close, '}').Replace(BashMarks.Group.ToString(), "", StringComparison.Ordinal);
}
