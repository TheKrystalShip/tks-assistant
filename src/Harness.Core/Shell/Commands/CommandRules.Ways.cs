namespace TheKrystalShip.Harness.Shell.Commands;

// What stands behind "&&", "||" or in a branch runs on some of the ways a command may go and not on others, and a "cd" whose folder is
// not there leaves the shell where it was. The command is read once for each way that leaves something else behind.
internal sealed partial class CommandRules
{
    // The ways a command is read for one by one, and those that one part of it is told apart in. Beyond them it is read once more
    // with all of them as one, in which what differs between them is not known.
    private const int MostWays = 32;
    private const int MostTold = 16;

    // The way this reading takes at each place that leaves several: those it was given, then the first of each.
    private readonly int[] _given;
    private readonly bool _asOne;
    private readonly List<(int Way, int Of)> _taken = [];

    // How the last command ended, as "&&" and "||" see it; null where that is not known.
    private bool? _went;

    // Whether something takes what is printed here: a value, the next command, a file.
    private bool _heard;

    /// <summary>What ends a part of a command, so that what stands behind it there does not run.</summary>
    private enum Gone
    {
        No,
        Continue,
        Break,
        Return,
        Exit,
    }

    /// <summary>One way through a part of a command.</summary>
    /// <param name="Before">What it printed before its last command.</param>
    /// <param name="Last">What its last command printed.</param>
    /// <param name="Went">How that ended; null where it is not known.</param>
    private readonly record struct Way(Scope Scope, string Before, string Last, bool? Went);

    // The way taken where several leave something else behind; none where all are read as one.
    private int? Taken(int of)
    {
        if (_asOne)
            return null;
        Spend();
        if (_ofDisk)
            return 0;
        var way = _taken.Count < _given.Length ? _given[_taken.Count] : 0;
        _taken.Add((way, of));
        return way;
    }

    private string Chain(BashChain chain, Scope scope, string? input)
    {
        var first = Walk(chain.First, scope, input);
        List<Way> ways = [new(scope, "", first, _went)];
        foreach (var (otherwise, command) in chain.Then)
        {
            var next = new List<Way>();
            foreach (var way in ways)
            {
                if (way.Scope.Gone != Gone.No)
                {
                    next.Add(way);
                    continue;
                }

                // "&&" goes on where the last command succeeded, "||" where it failed. One of which that is not known printed
                // nothing where it failed.
                var (goes, stays) = (way.Went != otherwise, way.Went != !otherwise);
                string Printed(bool failed) => Both(way.Before, failed && way.Went is null ? "" : way.Last);
                Way? on = null;
                if (goes)
                {
                    var there = stays ? CopyOf(way.Scope) : way.Scope;
                    on = new Way(there, Printed(failed: otherwise), Walk(command, there, input), _went);
                }

                Way? off = stays ? way with { Before = Printed(failed: !otherwise), Last = "", Went = otherwise } : null;
                // The way on which nothing fails goes first.
                next.AddRange(new[] { otherwise ? off : on, otherwise ? on : off }.OfType<Way>());
            }

            ways = Told(next);
        }

        return Settled(ways, scope);
    }

    private string Branches(BashBranches branches, Scope scope, string? input)
    {
        var printed = Walk(branches.First, scope, input);
        if (scope.Gone != Gone.No)
            return printed;
        var went = branches.IsCase ? null : _went;
        var chosen = Chosen(branches, scope);
        var ways = new List<Way>();
        for (var i = went == false ? 1 : 0; i < (went == true ? 1 : branches.Branches.Count); i++)
        {
            if (chosen?.Contains(i) == false)
                continue;
            var there = CopyOf(scope);
            var said = Walk(branches.Branches[i], there, input);
            ways.Add(new Way(there, printed, said, _went));
        }

        if (went != true && !branches.Whole)
            ways.Add(new Way(scope, printed, "", true));
        return Settled(ways, scope);
    }

    // The branches of a "case" that a script of the disk may take, up to the first it does take; null where that is not looked at.
    private List<int>? Chosen(BashBranches branches, Scope scope)
    {
        if (!_ofDisk || branches is not { Patterns: { } patterns, First: BashTest { Words: [var word] } })
            return null;
        var subject = ValueOf(word, scope);
        var chosen = new List<int>();
        for (var i = 0; i < patterns.Count; i++)
        {
            var answers = patterns[i].Select(p => IsAsSaid(subject, string.Concat(p.Parts.Select(part => ValueOf(part, scope))))).ToList();
            if (answers.Exists(a => a != false))
                chosen.Add(i);
            if (answers.Contains(true))
                break;
        }

        return chosen;
    }

    // One turn of a loop, with the ways through it that left for the next one.
    private string Turn(BashNode body, Scope scope, string? input)
    {
        var left = scope.OfTurn = [];
        var printed = Walk(body, scope, input);
        Rejoined(scope, left, Gone.Continue);
        return printed;
    }

    // Goes on behind a part of the command that some of its ways left early.
    private void Rejoined(Scope scope, List<Scope> left, Gone by)
    {
        if (scope.Gone == by)
            scope.Gone = Gone.No;
        if (left.Count > 0)
            Settled([new Way(scope, "", "", null), .. left.Select(l => new Way(l, "", "", null))], scope);
    }

    // Goes on with one of the ways there are: the only one, the one this reading takes, or one for all of them.
    private string Settled(List<Way> ways, Scope scope)
    {
        ways = Told(ways);
        // A way that left goes on where it left to, as long as another one goes on here.
        if (ways.Exists(w => w.Scope.Gone == Gone.No))
        {
            foreach (var gone in ways.Where(w => w.Scope.Gone != Gone.No))
                gone.Scope.LeavesTo?.Add(CopyOf(gone.Scope).Back());
            ways.RemoveAll(w => w.Scope.Gone != Gone.No);
        }

        var way = ways.Count == 1 ? ways[0] : Taken(ways.Count) is { } taken ? ways[taken] : AsOne(ways);
        scope.Take(way.Scope);
        _went = way.Went;
        return Both(way.Before, way.Last);
    }

    // The ways that leave something else behind, each once.
    private List<Way> Told(List<Way> ways)
    {
        if (ways.Count == 1)
            return ways;
        var told = new List<Way>();
        foreach (var way in ways)
        {
            var same = told.FindIndex(t => Alike(t, way));
            if (same < 0)
                told.Add(way);
            else if (told[same].Went != way.Went)
                told[same] = told[same] with { Went = null };
        }

        return told.Count <= MostTold ? told : [AsOne(told)];
    }

    private bool Alike(Way one, Way other)
    {
        Spend(1 + (one.Scope.Size / EntriesAStep));
        return (!_heard || (Alike(one.Before, other.Before) && Alike(one.Last, other.Last))) && (ReferenceEquals(one.Scope, other.Scope) || one.Scope.IsAs(other.Scope));
    }

    // What a program of this machine prints may be nothing as well.
    private static bool Alike(string one, string other) => one == other || (IsNothingOrOfMachine(one) && IsNothingOrOfMachine(other));

    private static bool IsNothingOrOfMachine(string text) => text.All(c => c == BashMarks.OfMachine || char.IsWhiteSpace(c));

    private Way AsOne(List<Way> ways)
    {
        var going = ways.Exists(w => w.Scope.Gone == Gone.No) ? ways.FindAll(w => w.Scope.Gone == Gone.No) : ways;
        var scope = CopyOf(going[0].Scope);
        foreach (var way in going.Skip(1))
        {
            Spend(1 + (way.Scope.Size / EntriesAStep));
            scope.Join(way.Scope);
        }

        return new Way(scope, One(w => w.Before), One(w => w.Last), going.TrueForAll(w => w.Went == going[0].Went) ? going[0].Went : null);

        string One(Func<Way, string> text) =>
            going.TrueForAll(w => Alike(text(w), text(going[0]))) ? text(going[0])
            : going.Exists(w => text(w).Contains(BashMarks.Fetched, StringComparison.Ordinal)) ? Fetched
            : Unknown;
    }
}
