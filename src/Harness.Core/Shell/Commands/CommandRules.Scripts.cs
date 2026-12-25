namespace TheKrystalShip.Harness.Shell.Commands;

// A script that lies on the disk is read when it is run, after the command and by itself: once, on the way on which nothing in it fails,
// and with a budget all scripts of a command share. Its arguments are known, so its tests of them are answered. Only what is found in it
// counts and never what is not known: most of a project's own scripts hold something that only their run makes known, and asking about
// each of those would be asking about every script.
internal sealed partial class CommandRules
{
    private const int MostScripts = 32;

    // Whether this reads a script of the disk, in which what is not known passes by.
    private readonly bool _ofDisk;
    private readonly List<(string Path, bool Loaded, Scope Scope)> _scripts = [];

    // Reads the scripts a command runs, and those they run.
    private static void Scripts(CommandPlace place, IEnumerable<(string Path, bool Loaded, Scope Scope)> run, List<CommandFinding> found, List<string> ran)
    {
        var waiting = new Queue<(string Path, bool Loaded, Scope Scope)>(run);
        var read = new List<(string Path, Scope Scope)>();
        var spent = 0;
        while (read.Count < MostScripts && spent < MostSteps && waiting.TryDequeue(out var script))
        {
            var (path, loaded, scope) = script;
            if (read.Exists(r => r.Path == path && r.Scope.IsAs(scope)))
                continue;
            read.Add((path, scope.Copy()));
            if (place.Disk.Script(path, MostText) is not { } text || (!loaded && !IsOfShell(text)))
                continue;
            var rules = new CommandRules(place, [], asOne: false, spent, ofDisk: true);
            rules.Reads(text, scope);
            spent = rules._steps;
            found.AddRange(rules._found);
            ran.AddRange(rules._ran);
            foreach (var next in rules._scripts)
                waiting.Enqueue(next);
        }
    }

    // One without a first line that names its program is run by the shell.
    private static bool IsOfShell(string text) =>
        !text.StartsWith("#!", StringComparison.Ordinal) || Shells.Contains(text.Split('\n')[0].Split(' ', '/', '\t', '\r').LastOrDefault(w => w.Length > 0 && w[0] != '-') ?? "");

    // Notes a script of the disk that is run in this scope, or loaded into it.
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
}
