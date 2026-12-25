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
    /// <summary>What earlier commands downloaded, but for what has run since.</summary>
    public DownloadList Downloaded { get; init; } = DownloadList.None;

    /// <summary>What lies on the disk before the command runs.</summary>
    public CommandDisk Disk { get; init; } = CommandDisk.None;
}

/// <summary>What a command was read to do.</summary>
/// <param name="Met">The rules it meets, in the order it meets them; none for one that need not ask.</param>
/// <param name="Downloads">What it downloads: files, or the pattern of those whose names it does not say.</param>
/// <param name="Ran">Those files it runs that are a download, or may be one.</param>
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
/// <c>THIRD-PARTY-NOTICES.txt</c>. A shell script that lies on the disk is read where it is run by its name, and only what is
/// found in it counts. The code of another language and an archive are not opened: what is in them passes by, and so does what a
/// program of this machine prints to be run, as <c>ssh-agent -s</c> does.
/// </remarks>
internal sealed partial class CommandRules
{
    // What the reading of a command may take, all its ways together: a step for each command, word, value and file it names, and one
    // more for every so many characters or names that are kept or copied for it. What a reading holds in memory grows with nothing
    // else. No command a person would write comes near it.
    private const int MostSteps = 60_000;
    private const int CopiedAStep = 64;
    private const int EntriesAStep = 8;
    private const int MostNested = 16;
    private const int MostTurns = 64;
    private const int MostText = 256 * 1024;

    private const string Unknown = "\uE000";
    private const string Fetched = "\uE001";
    private const string OfMachine = "\uE002";

    private readonly CommandPlace _place;
    private readonly List<CommandFinding> _found = [];
    private readonly List<(string Script, Scope Scope, bool Loaded)> _atEnd = [];

    // The home and the project, each by its path and, where a link leads to it, by its real one.
    private readonly string[] _homes;
    private readonly string[] _projects;
    private int _steps;
    private int _most = MostSteps;
    private int _nested;

    private CommandRules(CommandPlace place, DiskReading disk, int[] ways, bool asOne, int spent, bool ofDisk = false)
    {
        (_place, _disk, _given, _asOne, _steps, _ofDisk) = (place, disk, ways, asOne, spent, ofDisk);
        _homes = [.. new[] { place.Home, place.Disk.Real(place.Home) }.Select(h => h.TrimEnd('/')).Distinct()];
        _projects = [.. new[] { place.Project, place.Disk.Real(place.Project) }.Select(p => p.TrimEnd('/')).Distinct()];
        _others = [.. place.Downloaded.Others.Where(o => !IsPattern(o))];
        _otherPatterns = [.. place.Downloaded.Others.Where(IsPattern)];
    }

    /// <summary>Reads <paramref name="command"/>, which is not run.</summary>
    public static CommandReading Of(string command, CommandPlace place)
    {
        // A character of the marks' own range has no meaning of its own in a command.
        if (command.AsSpan().IndexOfAnyInRange(BashMarks.Unknown, BashMarks.Group) >= 0)
            return CommandReading.Unclear;

        var (found, made, ran) = (new List<CommandFinding>(), new List<string>(), new List<string>());
        var scripts = new List<(string Path, bool Loaded, Scope Scope)>();
        var disk = new DiskReading();
        var ways = new Stack<int[]>([[]]);
        var spent = 0;
        for (var read = 0; ways.TryPop(out var way); read++)
        {
            var asOne = read == MostWays || spent > MostSteps / 2;
            var rules = new CommandRules(place, disk, way, asOne, spent);
            var whole = rules.Reads(command, new Scope { Directory = place.Directory });
            found.AddRange(rules._found);
            made.AddRange(rules._made.Where(m => rules._files.GetValueOrDefault(m) == Fetched));
            ran.AddRange(rules._ran);
            scripts.AddRange(rules._scripts);
            spent = rules._steps;
            if (asOne || !whole)
                break;
            for (var at = way.Length; at < Math.Min(rules._taken.Count, MostWays); at++)
                for (var other = rules._taken[at].Of - 1; other > 0; other--)
                    ways.Push([.. rules._taken.Take(at).Select(t => t.Way), other]);
        }

        Scripts(place, disk, scripts, found, ran);
        return new CommandReading([.. found.Distinct()], [.. made.Distinct()], [.. ran.Distinct()]);
    }

    // Reads the command for one of its ways; answers whether it came to the end.
    private bool Reads(string command, Scope scope)
    {
        try
        {
            foreach (var download in _place.Downloaded.Made)
                Note(download, Fetched);
            Script(command, scope, null);
            for (var i = 0; i < _atEnd.Count; i++)
            {
                var (script, inside, loaded) = (_atEnd[i].Script, CopyOf(_atEnd[i].Scope).Back(), _atEnd[i].Loaded);
                if (loaded)
                    AsLoaded(inside, () => Script(script, inside, null));
                else
                    Script(script, inside, null);
            }

            return true;
        }
        catch (TooMuchException)
        {
            Unclear();
            return false;
        }
    }

    private void Found(string rule, string title, string? folder = null) => _found.Add(new CommandFinding(rule, title, folder));

    private void Unclear()
    {
        if (!_ofDisk)
            _found.Add(CommandFinding.Unclear);
    }

    // ---- what the reading takes ---------------------------------------------------------------

    // Gives the reading up where it takes too much, or where the stack, which may be a small one, runs out.
    private void Spend(int steps = 1)
    {
        if ((_steps += steps) > _most || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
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

        public Dictionary<string, string> Variables { get; private set; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<string>> Arrays { get; private set; } = new(StringComparer.Ordinal);

        public Dictionary<string, BashNode> Functions { get; private set; } = new(StringComparer.Ordinal);

        /// <summary>The script's or function's own arguments; null when they are not known.</summary>
        public List<string>? Arguments { get; set; } = [];

        /// <summary>What the script calls itself.</summary>
        public string Itself { get; set; } = "bash";

        /// <summary>Whether something ran here that may have set any variable.</summary>
        public bool Sourced { get; set; }

        /// <summary>Whether a command that fails ends the script, as "set -e" has it.</summary>
        public bool Strict { get; set; }

        /// <summary>What ended the part that runs here; nothing in it runs from there on.</summary>
        public Gone Gone { get; set; }

        /// <summary>The ways that left the turn of the loop this is in, the loop, and the function; null outside of one.</summary>
        public List<Scope>? OfTurn { get; set; }

        public List<Scope>? OfLoop { get; set; }

        public List<Scope>? OfCall { get; set; }

        /// <summary>Where a way that is gone goes on; null for one that ends the shell.</summary>
        public List<Scope>? LeavesTo => Gone switch { Gone.Continue => OfTurn, Gone.Break => OfLoop, Gone.Return => OfCall, _ => null };

        public int Size => Variables.Count + Arrays.Count + Arrays.Values.Sum(a => a.Count) + Functions.Count + (Arguments?.Count ?? 0);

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
            Strict = Strict,
            Gone = Gone,
            OfTurn = OfTurn,
            OfLoop = OfLoop,
            OfCall = OfCall,
        };

        /// <summary>This, gone on with where its way left to.</summary>
        public Scope Back()
        {
            Gone = Gone.No;
            return this;
        }

        /// <summary>This, as a shell of its own has it: what leaves a loop or a function there leaves none out here.</summary>
        public Scope Apart()
        {
            OfTurn = OfLoop = OfCall = null;
            return this;
        }

        /// <summary>Becomes <paramref name="other"/>, which nothing else goes on with.</summary>
        public void Take(Scope other)
        {
            if (ReferenceEquals(this, other))
                return;
            (Directory, Unplaced, Away, Arguments, Itself, Sourced, Strict) = (other.Directory, other.Unplaced, other.Away, other.Arguments, other.Itself, other.Sourced, other.Strict);
            (Variables, Arrays, Functions, Gone, OfTurn, OfLoop, OfCall) = (other.Variables, other.Arrays, other.Functions, other.Gone, other.OfTurn, other.OfLoop, other.OfCall);
        }

        /// <summary>Whether what runs here runs as it does in <paramref name="other"/>.</summary>
        public bool IsAs(Scope other) =>
            Directory == other.Directory && Unplaced == other.Unplaced && Away == other.Away && Itself == other.Itself && Sourced == other.Sourced && Strict == other.Strict && Gone == other.Gone
            && Variables.Count == other.Variables.Count && Variables.All(v => other.Variables.TryGetValue(v.Key, out var value) && value == v.Value)
            && Arrays.Count == other.Arrays.Count && Arrays.All(a => other.Arrays.TryGetValue(a.Key, out var items) && items.SequenceEqual(a.Value))
            && Functions.Count == other.Functions.Count && Functions.All(f => other.Functions.TryGetValue(f.Key, out var body) && ReferenceEquals(body, f.Value))
            && (Arguments is null ? other.Arguments is null : other.Arguments is not null && Arguments.SequenceEqual(other.Arguments));

        /// <summary>Takes in that <paramref name="other"/> may have run or not: what differs is not known.</summary>
        public void Join(Scope other)
        {
            foreach (var name in Variables.Keys.Union(other.Variables.Keys).ToList())
            {
                if (!Variables.TryGetValue(name, out var mine) || !other.Variables.TryGetValue(name, out var theirs) || mine != theirs)
                    Variables[name] = Unknown;
            }

            foreach (var (name, items) in other.Arrays.Where(a => !Arrays.TryGetValue(a.Key, out var mine) || !mine.SequenceEqual(a.Value)).ToList())
                Arrays[name] = items is [Unknown] ? items : [Unknown];

            foreach (var (name, body) in other.Functions)
                Functions.TryAdd(name, body);
            if (Arguments is not null && (other.Arguments is null || !Arguments.SequenceEqual(other.Arguments)))
                Arguments = null;
            if (Directory != other.Directory)
                Directory = Unknown;
            Sourced |= other.Sourced;
            Unplaced |= other.Unplaced;
        }
    }

    private Scope CopyOf(Scope scope)
    {
        Spend(1 + (scope.Size / EntriesAStep));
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
        if (scope.Gone != Gone.No)
            return "";
        switch (node)
        {
            case BashCommand command:
                return Command(command, scope, input);
            case BashSequence sequence:
                var printed = "";
                _went = true;
                foreach (var each in sequence.Commands)
                {
                    printed = Both(printed, Walk(each, scope, input));
                    if (scope.Strict && _went == false && each is BashCommand)
                        scope.Gone = Gone.Exit;
                }

                return printed;
            case BashChain chain:
                return Chain(chain, scope, input);
            case BashNot not:
                printed = Walk(not.Command, scope, input);
                _went = !_went;
                return printed;
            case BashUnread:
                Unclear();
                return Unknown;
            case BashPipeline pipeline:
                var (passed, heard) = (input, _heard);
                for (var i = 0; i < pipeline.Stages.Count; i++)
                {
                    _heard = heard || i < pipeline.Stages.Count - 1;
                    passed = Walk(pipeline.Stages[i], CopyOf(scope).Apart(), passed);
                }

                (_heard, _went) = (heard, null);
                return passed ?? "";
            case BashGroup group:
                return Into(group.Redirects, scope, input, given => Walk(group.Body, group.Apart ? CopyOf(scope).Apart() : scope, given));
            case BashFor loop:
                return Into(loop.Redirects, scope, input, given => Loop(loop, scope, given));
            case BashWhile loop:
                return Into(loop.Redirects, scope, input, given => Loop(loop, scope, given));
            case BashBranches branches:
                return Into(branches.Redirects, scope, input, given => Branches(branches, scope, given));
            case BashFunction function:
                scope.Functions[function.Name] = function.Body;
                if (_loading)
                    _disk.Functions.Add(function.Body);
                _went = true;
                return "";
            case BashTest { Counts: true } sum:
                _went = Counted(string.Concat(sum.Words.Select(w => ValueOf(w, scope))), scope);
                return "";
            case BashTest test:
                // Nothing is split there, so an empty value is a word as well.
                _went = Answer([.. test.Words.SelectMany(w => Fields(w, scope) is { Count: > 0 } fields ? fields : [""])], scope);
                return "";
            default:
                throw new InvalidOperationException($"{node.GetType().Name} is no part of a command.");
        }
    }

    // Runs a part of the command with its redirections made.
    private string Into(IReadOnlyList<BashRedirect> redirects, Scope scope, string? input, Func<string?, string> run)
    {
        var (given, sink) = Redirected(redirects, scope, input);
        var heard = _heard;
        _heard = sink is { } to ? to.File != "/dev/null" : heard;
        var printed = Sunk(run(given), sink, scope);
        _heard = heard;
        return printed;
    }

    private string Loop(BashFor loop, Scope scope, string? input)
    {
        // A list of its own: what is repeated may change the arguments it goes over.
        List<string> values = loop.Words is null ? scope.Arguments is { } own ? [.. own] : [Unknown] : [.. loop.Words.SelectMany(w => Fields(w, scope))];
        if (values.Count > MostTurns)
            values = [Unknown];
        var printed = "";
        var outer = (scope.OfTurn, scope.OfLoop);
        var left = scope.OfLoop = [];
        foreach (var value in values)
        {
            scope.Variables[loop.Name] = value;
            printed = Both(printed, Turn(loop.Body, scope, input));
            if (scope.Gone != Gone.No)
                break;
        }

        Rejoined(scope, left, Gone.Break);
        (scope.OfTurn, scope.OfLoop) = outer;
        _went = null;
        return printed;
    }

    private string Loop(BashWhile loop, Scope scope, string? input)
    {
        var printed = "";
        var outer = (scope.OfTurn, scope.OfLoop);
        var left = scope.OfLoop = [];
        // One that reads known lines goes over each, as "find … | while read" does.
        if (input is not null && !BashMarks.Unsure(input) && Reads(loop.Condition) && Lines(input) is { Count: <= MostTurns } lines)
        {
            foreach (var line in lines)
            {
                Walk(loop.Condition, scope, line);
                printed = Both(printed, Turn(loop.Body, scope, null));
                if (scope.Gone != Gone.No)
                    break;
            }

            Rejoined(scope, left, Gone.Break);
        }
        else if (!Turns(loop, scope, input, left, ref printed))
        {
            // What one turn changes is not known in the next, and what the next makes of that not in the one after.
            for (var turn = 0; turn < 3; turn++)
            {
                var before = CopyOf(scope);
                Walk(loop.Condition, scope, input);
                printed = Both(printed, Turn(loop.Body, scope, input));
                scope.Back().Join(before);
                left.ForEach(scope.Join);
                left.Clear();
                if (scope.IsAs(before))
                    break;
            }
        }

        (scope.OfTurn, scope.OfLoop) = outer;
        _went = null;
        return printed;
    }

    // The turns of a loop whose condition is known, as one over a script's own arguments is; false for one that goes on past it.
    private bool Turns(BashWhile loop, Scope scope, string? input, List<Scope> left, ref string printed)
    {
        for (var turn = 0; _ofDisk && turn < MostTurns / 4; turn++)
        {
            var going = CopyOf(scope);
            Walk(loop.Condition, going, input);
            if (_went is not { } went)
                return false;
            scope.Take(going);
            if (went != loop.Until)
                printed = Both(printed, Turn(loop.Body, scope, input));
            if (went == loop.Until || scope.Gone != Gone.No)
            {
                Rejoined(scope, left, Gone.Break);
                return true;
            }
        }

        return false;
    }

    private static bool Reads(BashNode node) => node switch
    {
        BashCommand { Words: [{ Bare: "read" }, ..] } => true,
        BashSequence sequence => sequence.Commands.Any(Reads),
        BashChain chain => Reads(chain.First) || chain.Then.Any(t => Reads(t.Command)),
        BashNot not => Reads(not.Command),
        _ => false,
    };

    private string Command(BashCommand command, Scope scope, string? input)
    {
        // One that only sets variables ends as the last command substituted into them.
        _went = true;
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

        var heard = _heard;
        _heard = sink is { } to ? to.File != "/dev/null" : heard;
        var printed = Run(fields, scope, given);
        _heard = heard;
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
                return Printed(substitution.Script, scope, null).TrimEnd('\n');
            case BashArithmetic sum:
                ValueOf(sum.Inside, scope);
                return Number;
            case BashProcess process:
                var path = $"/dev/fd/{100 + _opened++}";
                var printed = Printed(process.Script, scope, process.Reads ? null : Unknown);
                Note(path, process.Reads ? printed : "");
                return path;
            default:
                throw new InvalidOperationException($"{part.GetType().Name} is no part of a word.");
        }
    }

    // What a command substituted into a word prints.
    private string Printed(BashNode script, Scope scope, string? input)
    {
        var heard = _heard;
        _heard = true;
        var printed = Walk(script, CopyOf(scope).Apart(), input);
        _heard = heard;
        return printed;
    }

    private static string HomeOf(string user) => user is "" or "root" ? "/root" : "/home/" + user;

    private string ValueOf(BashVariable variable, Scope scope)
    {
        if (variable.Index is not null)
            ValueOf(variable.Index, scope);
        if (variable.Operator is "#" or "#[" && variable.Operand is { Parts.Count: 0 })
            return Number;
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

    // A number that only the run makes known. What a command does seldom turns on it, so one stands for all, but in a script of the
    // disk, whose tests are answered.
    private string Number => _ofDisk ? Unknown : "1";

    private string Lookup(string name, Scope scope)
    {
        if (name.Length > 0 && char.IsAsciiDigit(name[0]))
            return name == "0" ? scope.Itself
                : scope.Arguments is null ? Unknown
                : int.TryParse(name, out var index) && index <= scope.Arguments.Count ? scope.Arguments[index - 1] : "";
        if (name == "#" && scope.Arguments is not null)
            return scope.Arguments.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // "$$", "$?" and their like are numbers.
        if (name.Length == 1 && !char.IsAsciiLetter(name[0]) && name != "_")
            return Number;

        if (scope.Variables.TryGetValue(name, out var value))
            return value;
        return name switch
        {
            "PWD" => scope.Directory,
            "HOME" => _place.Home,
            "RANDOM" or "SECONDS" or "LINENO" or "UID" or "EUID" or "PPID" or "BASHPID" => Number,
            "HOSTNAME" or "HOSTTYPE" or "OSTYPE" or "MACHTYPE" or "BASH" or "BASH_VERSION" => _ofDisk ? Unknown : "word",
            "OLDPWD" or "REPLY" or "_" or "BASH_SOURCE" or "FUNCNAME" or "PIPESTATUS" or "OPTARG" => Unknown,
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
