namespace TheKrystalShip.Harness.Shell.Commands;

// A script that lies on the disk is read when it is run, after the command and by itself: once, on the way on which nothing in it fails,
// and with a budget all scripts of a command share. Its arguments are known, so its tests of them are answered. Only what is found in it
// counts and never what is not known: most of a project's own scripts hold something that only their run makes known, and asking about
// each of those would be asking about every script. One that is loaded is read where that stands, in the shell that loads it, which has
// from then on what it defines; it is read by the same rules, and so is a function of it wherever it is called.
internal sealed partial class CommandRules
{
    private const int MostScripts = 32;

    // What the scripts of a command have in common, all its ways together: the steps they took, the files that were loaded, and the
    // functions those define.
    private sealed class DiskReading
    {
        public int Steps { get; set; }

        public Dictionary<string, BashNode?> Loaded { get; } = new(StringComparer.Ordinal);

        public HashSet<BashNode> Functions { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private readonly DiskReading _disk;

    // Whether this reads a script of the disk, in which what is not known passes by, and whether that is one a shell loaded.
    private bool _ofDisk;
    private bool _loading;

    // The files being loaded, one by another; one that loads itself is not followed round.
    private readonly List<string> _loads = [];
    private readonly List<(string Path, bool Loaded, Scope Scope)> _scripts = [];

    // Reads the scripts a command runs, and those they run.
    private static void Scripts(CommandPlace place, DiskReading disk, IEnumerable<(string Path, bool Loaded, Scope Scope)> run, List<CommandFinding> found, List<string> ran)
    {
        var waiting = new Queue<(string Path, bool Loaded, Scope Scope)>(run);
        var read = new List<(string Path, Scope Scope)>();
        while (read.Count < MostScripts && disk.Steps < MostSteps && waiting.TryDequeue(out var script))
        {
            var (path, loaded, scope) = script;
            if (read.Exists(r => r.Path == path && r.Scope.IsAs(scope)))
                continue;
            read.Add((path, scope.Copy()));
            if (place.Disk.Script(path, MostText) is not { } text || (!loaded && !IsOfShell(text)))
                continue;
            var rules = new CommandRules(place, disk, [], asOne: false, disk.Steps, ofDisk: true);
            rules.Reads(text, scope);
            disk.Steps = rules._steps;
            found.AddRange(rules._found);
            ran.AddRange(rules._ran);
            foreach (var next in rules._scripts)
                waiting.Enqueue(next);
        }
    }

    // One without a first line that names its program is run by the shell.
    private static bool IsOfShell(string text) =>
        !text.StartsWith("#!", StringComparison.Ordinal) || Shells.Contains(text.Split('\n')[0].Split(' ', '/', '\t', '\r').LastOrDefault(w => w.Length > 0 && w[0] != '-') ?? "");

    // Notes a script of the disk that is run in this scope.
    private void RunsScript(string file, Scope scope, bool loaded)
    {
        var path = Resolved(file, scope);
        if (scope.Away || BashMarks.Unsure(path) || IsPattern(path))
            return;
        var inside = CopyOf(scope).Apart();
        inside.Variables["BASH_SOURCE"] = path;
        inside.Arrays["BASH_SOURCE"] = [path];
        _scripts.Add((path, loaded, inside));
    }

    // Reads a file of the disk as the shell of this scope loads it: what it defines stays, and so does the folder it goes to.
    private void Loads(List<string> args, Scope scope)
    {
        var path = Resolved(args[0], scope);
        if (scope.Away || BashMarks.Unsure(path) || IsPattern(path) || _loads.Contains(path))
            return;
        _loads.Add(path);
        AsLoaded(scope, () =>
        {
            if (!_disk.Loaded.TryGetValue(path, out var script))
                _disk.Loaded[path] = script = _place.Disk.Script(path, MostText) is { } text ? BashParser.Parse(Made(BashMarks.Written(text))) : null;
            if (script is null)
                return "";
            var (named, listed, arguments) = (scope.Variables.GetValueOrDefault("BASH_SOURCE"), scope.Arrays.GetValueOrDefault("BASH_SOURCE"), scope.Arguments);
            (scope.Variables["BASH_SOURCE"], scope.Arrays["BASH_SOURCE"]) = (path, [path]);
            if (args.Count > 1)
                scope.Arguments = args[1..];
            Returned(scope, () => Walk(script, scope, null));
            scope.Arguments = arguments;
            scope.Variables.Remove("BASH_SOURCE");
            scope.Arrays.Remove("BASH_SOURCE");
            if (named is not null && listed is not null)
                (scope.Variables["BASH_SOURCE"], scope.Arrays["BASH_SOURCE"]) = (named, listed);
            return "";
        });
        _loads.Remove(path);
    }

    // Runs what a loaded file brought into a shell. It counts with the scripts of the disk and may take half of what is left for them;
    // of what takes more, nothing stays. It ends no shell: a common file's functions look at the machine and end where something is
    // missing, which is not known here. In a command that was typed, what is not known of it passes by as in a script.
    private string AsLoaded(Scope scope, Func<string> run)
    {
        if (_loading)
            return run();
        var typed = !_ofDisk;
        var before = CopyOf(scope);
        var (steps, most, nested, heard) = (_steps, _most, _nested, _heard);
        (_ofDisk, _loading, _steps) = (true, true, typed ? _disk.Steps : steps);
        _most = _steps + ((most - _steps) / 2);
        string printed;
        try
        {
            printed = run();
        }
        catch (TooMuchException)
        {
            (printed, _nested, _heard, _steps, _went) = (OfMachine, nested, heard, _most, null);
            scope.Take(before.Copy());
        }

        (_loading, _most) = (false, most);
        if (scope.Gone == Gone.Exit)
        {
            scope.Back();
            _went = null;
        }

        if (!typed)
            return printed;
        (_disk.Steps, _steps, _ofDisk, _went) = (_steps, steps, false, null);
        foreach (var (name, value) in scope.Variables.Where(v => v.Value.Contains(BashMarks.Unknown) && before.Variables.GetValueOrDefault(v.Key) != v.Value).ToList())
            scope.Variables[name] = Passed(value);
        foreach (var (name, items) in scope.Arrays.Where(a => a.Value.Exists(i => i.Contains(BashMarks.Unknown)) && before.Arrays.GetValueOrDefault(a.Key) != a.Value).ToList())
            scope.Arrays[name] = [.. items.Select(Passed)];
        if (BashMarks.Unsure(scope.Directory))
            (scope.Directory, scope.Unplaced) = (before.Directory, true);
        return Passed(printed);

        static string Passed(string value) => value.Replace(BashMarks.Unknown, BashMarks.OfMachine);
    }
}
