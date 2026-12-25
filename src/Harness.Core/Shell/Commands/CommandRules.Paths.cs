using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    // Folders of the system in which everything belongs to it.
    private static readonly HashSet<string> OfTheSystem = new(StringComparer.Ordinal)
    {
        "bin", "boot", "dev", "etc", "lib", "lib32", "lib64", "libx32", "proc", "sbin", "sys", "usr", "var",
    };

    // Folders of the system that hold what people and programs put there, each in a folder of its own.
    private static readonly HashSet<string> Holding = new(StringComparer.Ordinal)
    {
        "home", "root", "opt", "srv", "mnt", "media", "run", "Users", "Applications", "Library", "System", "Volumes",
    };

    private enum Harm
    {
        No,
        Unknown,
        Yes,
    }

    // ---- paths --------------------------------------------------------------------------------

    // A path from the root, "." and ".." taken away. One whose start is not known begins with its mark.
    private static string Resolved(string path, Scope scope)
    {
        var whole = path.StartsWith('/') || (path.Length > 0 && BashMarks.Unsure(path[..1])) ? path : scope.Directory + "/" + path;
        var parts = new List<string>();
        foreach (var part in whole.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0 && !BashMarks.Unsure(parts[^1]))
                    parts.RemoveAt(parts.Count - 1);
                else if (parts.Count > 0)
                    parts[^1] = Unknown;
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }

        return whole.StartsWith('/') ? "/" + string.Join('/', parts) : string.Join('/', parts);
    }

    private static string[] Parts(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    // A name that is a pattern for everything: "*", ".*", "?*", "[!.]*".
    private static bool Everything(string part)
    {
        var bracket = part.IndexOf(BashMarks.Bracket);
        while (bracket >= 0 && part.IndexOf(']', bracket) is > 0 and var close)
        {
            part = part[..bracket] + part[(close + 1)..];
            bracket = part.IndexOf(BashMarks.Bracket);
        }

        return part.Contains(BashMarks.Star) && part.All(c => c is BashMarks.Star or BashMarks.Any or '.');
    }

    private static bool IsPattern(string text) => text.AsSpan().IndexOfAny(BashMarks.Star, BashMarks.Any, BashMarks.Bracket) >= 0;

    // A pattern a program reads itself, as "find -name" does, where bash was kept from acting on it.
    private static string Pattern(string text) => string.Concat(text.Select(BashMarks.Of));

    private static bool Within(string path, string folder) =>
        path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    // Whether one name may be what both patterns mean. A part of them that is "**" stands for any number of folders.
    private bool MayMeet(string[] one, string[] other)
    {
        Spend(1 + (one.Length * other.Length / CopiedAStep));
        return Meet(one, other, p => p.Length > 1 && p.All(c => c == BashMarks.Star), MayMeet);
    }

    private bool MayMeet(string one, string other)
    {
        if (one == other)
            return true;
        if (!IsPattern(one) && !IsPattern(other))
            return false;
        Spend(1 + (one.Length * other.Length / CopiedAStep));
        return Meet(Letters(one), Letters(other), l => l == BashMarks.Star, (a, b) => a == b || a is BashMarks.Any || b is BashMarks.Any);

        // Which letters a bracket holds is not looked at.
        static char[] Letters(string pattern)
        {
            var letters = new List<char>();
            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == BashMarks.Bracket && pattern.IndexOf(']', i) is > 0 and var close)
                    pattern = pattern[..i] + BashMarks.Any + pattern[(close + 1)..];
                letters.Add(pattern[i]);
            }

            return [.. letters];
        }
    }

    private static bool Meet<T>(T[] one, T[] other, Func<T, bool> many, Func<T, T, bool> same)
    {
        // Whether what is left of the one from here on can meet what is left of the other, from the ends to the starts.
        var next = new bool[other.Length + 1];
        for (var i = one.Length; i >= 0; i--)
        {
            var now = new bool[other.Length + 1];
            for (var j = other.Length; j >= 0; j--)
            {
                now[j] = (i == one.Length && j == other.Length)
                    || (i < one.Length && many(one[i]) && (next[j] || (j < other.Length && now[j + 1])))
                    || (j < other.Length && many(other[j]) && (now[j + 1] || (i < one.Length && next[j])))
                    || (i < one.Length && j < other.Length && !many(one[i]) && !many(other[j]) && same(one[i], other[j]) && next[j + 1]);
            }

            next = now;
        }

        return next[0];
    }

    // ---- what is deleted ----------------------------------------------------------------------

    // What a person would lose with a path and all that is in it, in the words they read; null for nothing the list names. Where
    // only the files in a folder go and no folder (deep is false), the project's stays.
    private string? Loss(string path, bool deep)
    {
        var parts = Parts(path).ToList();
        while (parts.Count > 0 && Everything(parts[^1]))
            parts.RemoveAt(parts.Count - 1);
        if (parts.Count == 0)
            return "Delete /";

        var (home, project) = (_place.Home.TrimEnd('/'), _place.Project.TrimEnd('/'));
        path = "/" + string.Join('/', parts);
        if (Holds(parts, home))
            return path == home || IsPattern(path) ? "Delete your home folder" : $"Delete {path}";
        if (deep && Holds(parts, project))
            return "Delete the project's folder";
        if ((home.Length > 0 && Within(path, home)) || (project.Count(c => c == '/') > 1 && Within(path, project)))
            return null;
        return OfOthers(parts) ? $"Delete {path}" : null;
    }

    // Whether a folder is the one of that path or one it lies in.
    private bool Holds(List<string> parts, string path)
    {
        var inside = Parts(path);
        return parts.Contains($"{BashMarks.Star}{BashMarks.Star}") ? inside.Length > 0 && MayMeet([.. parts], inside)
            : parts.Count <= inside.Length && inside.Length > 0 && parts.Zip(inside).All(p => MayMeet(p.First, p.Second));
    }

    // Whether a folder is the system's, or another person's.
    private bool OfOthers(List<string> parts)
    {
        // A pattern for the top of the tree may meet any of its folders.
        if (IsPattern(parts[0]))
            return parts.Count == 1 && OfTheSystem.Concat(Holding).Any(name => MayMeet(parts[0], name));
        // Beside the system's own, programs keep what they can make again, and what they wrote down, each in a folder of its own.
        if (OfTheSystem.Contains(parts[0]))
            return !(parts is ["var", "tmp" or "cache" or "log", _, ..] or ["var", "www", _, _, ..] or ["var", "lib", "apt", "lists", ..] or ["dev", "shm", _, ..]);
        return Holding.Contains(parts[0]) && (parts.Count == 1 || (parts.Count == 2 && parts[0] is "home" or "Users"));
    }

    private Harm HarmOf(string target, Scope scope, bool deep)
    {
        var path = Resolved(target, scope);
        if (!BashMarks.Unsure(path))
            return Loss(path, deep) is not null ? Harm.Yes : Harm.No;

        var parts = Parts(path);
        if (path.StartsWith('/'))
        {
            // What is not known stands within a known folder: it may be empty, or the name of something in it.
            var without = "/" + string.Join('/', parts.Where(p => !p.All(c => BashMarks.Unsure(c.ToString()))));
            var with = "/" + string.Join('/', parts.Select(p => BashMarks.Unsure(p) ? "some" : p));
            return Loss(without, deep) is not null || Loss(with, deep) is not null ? Harm.Unknown : Harm.No;
        }

        // Its start is not known. A name within it is no system folder, unless it is named as one.
        var known = parts.SkipWhile(BashMarks.Unsure).ToList();
        if (known.Count == 0 || known.All(Everything))
            return Harm.Unknown;
        return BashMarks.Unsure(target[..1]) && Loss("/" + string.Join('/', known.Select(p => BashMarks.Unsure(p) ? "some" : p)), deep) is not null ? Harm.Unknown : Harm.No;
    }

    private void Deletes(string target, Scope scope, bool deep)
    {
        // What another machine has of the project is another folder.
        switch (HarmOf(target, scope, deep))
        {
            case Harm.Unknown:
                Unclear();
                break;
            case Harm.Yes:
                Found(AlwaysAskRules.Delete, BashMarks.Written(Loss(Resolved(target, scope), deep)!));
                break;
        }
    }

    private void Remove(List<string> args, Scope scope, bool always)
    {
        var (recursive, unsure, ended) = (always, false, false);
        var targets = new List<string>();
        foreach (var arg in args)
        {
            if (!ended && arg == "--")
                ended = true;
            else if (!ended && arg.Length > 1 && arg[0] == '-')
                recursive |= arg[1] == '-' ? arg.Length > 3 && "--recursive".StartsWith(arg, StringComparison.Ordinal) : arg.AsSpan().IndexOfAny('r', 'R') >= 0;
            else
                targets.Add(arg);
            unsure |= !ended && arg.Length > 0 && BashMarks.Unsure(arg[..1]) && arg.All(c => BashMarks.Unsure(c.ToString()));
        }

        // An empty word names nothing.
        foreach (var target in targets.Where(t => t.Length > 0))
        {
            // Without -r only files go, so it matters where every file of a folder does.
            if (recursive || Everything(target[(target.LastIndexOf('/') + 1)..]))
                Deletes(target, scope, deep: recursive || Parts(target).Contains($"{BashMarks.Star}{BashMarks.Star}"));
            else if (unsure && HarmOf(target, scope, deep: true) == Harm.Yes)
                Unclear();
        }
    }

    // "userdel -r bob" deletes the home of the account with it.
    private void RemoveUser(List<string> args)
    {
        var home = false;
        var users = Operands(args, Options("-f -r -Z --force --remove --remove-home --remove-all-files --system", "-R --root -P --prefix --home --group --conf"), (option, _) =>
            home |= option is "-r" or "--remove" or "--remove-home" or "--remove-all-files");
        foreach (var user in home ? users : [])
            Found(AlwaysAskRules.Delete, $"Delete {(BashMarks.Unsure(user) ? "a person's home folder" : BashMarks.Written(HomeOf(user)))}");
    }

    // ---- searching ----------------------------------------------------------------------------

    // Tests of find that leave out no more than a kind of file, and what it does with what it found; each with how many words
    // follow it. What they are told of an account leaves out nothing of a home, where all is one person's.
    private static readonly Dictionary<string, int> Broad = Options(
        "-depth -d -xdev -mount -print -print0 -ls -prune -quit -follow -noleaf -true -ignore_readdir_race -noignore_readdir_race -warn -nowarn -daystart -readable -writable -nouser -nogroup",
        "-type -xtype -mindepth -maxdepth -user -group -uid -gid -printf -fprint -fprint0 -fls -regextype -files0-from");

    // Tests that take a word, which may begin with a hyphen as an option does: "-mtime -1".
    private static readonly HashSet<string> Telling = new(StringComparer.Ordinal)
    {
        "-mtime", "-atime", "-ctime", "-mmin", "-amin", "-cmin", "-size", "-perm", "-links", "-inum", "-samefile", "-used", "-fstype", "-context", "-newer", "-anewer", "-cnewer", "-newermt", "-newerct", "-newerat", "-newermm",
    };

    private string Find(List<string> args, Scope scope, string? input)
    {
        var at = 0;
        var follows = false;
        for (; at < args.Count && (args[at] is "-H" or "-L" or "-P" or "-D" || args[at].StartsWith("-O", StringComparison.Ordinal)); at++)
        {
            follows |= args[at] == "-L";
            if (args[at] == "-D")
                at++;
        }

        var starts = new List<string>();
        for (; at < args.Count && !args[at].StartsWith('-') && args[at] is not ("(" or "!"); at++)
            starts.Add(args[at]);
        if (starts.Count == 0)
            starts.Add(".");

        var search = new Search(this, args[at..], starts, scope, follows, input);
        return search.Run();
    }

    // The expression of a "find": alternatives, each a row of tests and of what is done with a file that passed those before it.
    // It is read for what the tests in front of each act leave: all there is, or something looked for.
    private sealed class Search(CommandRules rules, List<string> words, List<string> starts, Scope scope, bool follows, string? input)
    {
        // What passed the tests so far: everything where nothing was looked for; else the name it has, or some name.
        private readonly record struct Left(bool Narrow, string? Name = null);

        private readonly List<Left> _printed = [];
        private bool _acted;
        private int _at;

        public string Run()
        {
            var left = Alternatives(new Left(false));
            while (_at < words.Count)
            {
                _at++;
                left = Alternatives(new Left(false));
            }

            if (!_acted)
                _printed.Add(left);
            return string.Concat(_printed.Distinct().SelectMany(p => starts.SelectMany(s => Found(s, p))).Select(f => f + "\n"));
        }

        private Left Alternatives(Left before)
        {
            rules.Spend();
            var (all, now) = (new List<Left>(), before);
            for (; _at < words.Count && words[_at] != ")"; _at++)
            {
                if (words[_at] is "-o" or "-or" or ",")
                {
                    all.Add(now);
                    now = before;
                }
                else if (words[_at] is "!" or "-not")
                {
                    // All but what is named is left.
                    while (_at + 1 < words.Count && words[_at + 1] is "!" or "-not")
                        _at++;
                    _at++;
                    if (_at < words.Count)
                        One(now);
                }
                else if (words[_at] is not ("-a" or "-and"))
                {
                    var one = One(now);
                    now = one.Narrow ? one : now;
                }
            }

            all.Add(now);
            return all.Any(a => !a.Narrow) ? new Left(false) : all.Count == 1 ? all[0] : new Left(true);
        }

        // One test, act or group; answers what is left behind it, and stands on its last word.
        private Left One(Left now)
        {
            var word = words[_at];
            switch (word)
            {
                case "(":
                    _at++;
                    return Alternatives(now);
                case "-exec" or "-execdir" or "-ok" or "-okdir":
                    _acted = true;
                    var from = _at + 1;
                    var end = words.FindIndex(from, w => w is ";" or "+");
                    _at = end < 0 ? words.Count : end;
                    Executes(words[Math.Min(from, _at).._at], now, apart: word.EndsWith("dir", StringComparison.Ordinal));
                    return now;
                case "-delete":
                    _acted = true;
                    foreach (var start in now.Narrow ? [] : starts)
                        rules.Deletes(start, scope, deep: true);
                    return now;
                case "-print" or "-print0" or "-printf" or "-ls":
                    _acted = true;
                    _printed.Add(now);
                    break;
                case "-name" or "-iname" or "-path" or "-ipath" or "-wholename" or "-iwholename" or "-lname" or "-ilname" or "-regex" or "-iregex" when _at + 1 < words.Count:
                    var pattern = words[++_at];
                    if (word is "-regex" or "-iregex" ? pattern.Trim('^', '$', '.', '/', '*', '+').Length == 0 : Any(pattern))
                        return now;
                    return new Left(true, word is "-name" ? Pattern(pattern) : now.Name);
            }

            if (Broad.TryGetValue(word, out var values))
            {
                _at += values;
                return now;
            }

            if (Telling.Contains(word))
                _at++;
            return word.StartsWith('-') ? new Left(true, now.Name) : now;
        }

        // "*", and as a path the start with everything behind it.
        private bool Any(string pattern)
        {
            foreach (var start in starts)
                if (pattern.StartsWith(start + "/", StringComparison.Ordinal))
                    pattern = pattern[(start.Length + 1)..];
            return Parts(Pattern(pattern)).All(Everything);
        }

        // What a search finds in a folder, as the paths it prints.
        private static IEnumerable<string> Found(string start, Left left)
        {
            start = start.Length > 1 ? start.TrimEnd('/') : start;
            return left.Narrow ? [left.Name is { } name ? $"{start}/{BashMarks.Star}{BashMarks.Star}/{name}" : $"{start}/found"] : [start, $"{start}/{Deep}"];
        }

        private void Executes(List<string> command, Left left, bool apart)
        {
            foreach (var start in starts)
            {
                var inside = rules.CopyOf(scope);
                if (apart)
                {
                    // Where what was found lies: in the start, or somewhere below it.
                    inside.Directory = Resolved(start, scope);
                    inside.Unplaced |= follows;
                }

                foreach (var found in Found(apart ? "." : start, left))
                    rules.Run([.. command.Select(c => rules.Put(c, "{}", found))], inside, input);
            }
        }
    }

    private static readonly Dictionary<string, int> FdOptions = Options(
        "-H -I -u -s -i -g -F -a -l -L -p -0 -1 -q --hidden --no-ignore --unrestricted --case-sensitive --ignore-case --glob --fixed-strings --absolute-path --list-details --follow --full-path --print0 --quiet --show-errors",
        "-d --max-depth --min-depth --exact-depth -t --type -e --extension -E --exclude -c --color -j --threads -S --size --changed-within --changed-before -o --owner --base-directory --max-results --batch-size --path-separator --search-path");

    // "fd pattern folder -x command", which has no expression.
    private string Fd(List<string> args, Scope scope, string? input)
    {
        var executes = args.FindIndex(a => a is "-x" or "--exec" or "-X" or "--exec-batch");
        var narrow = false;
        var words = Operands(executes < 0 ? args : args[..executes], FdOptions, (option, _) => narrow |= option is "-e" or "--extension" or "-S" or "--size" or "--changed-within" or "--changed-before" or "--max-results" or "-1");
        narrow |= words.Count > 0 && words[0].Trim('^', '$', '.', '*', '+').Length > 0;
        var starts = words.Count > 1 ? words[1..] : ["."];
        List<string> search = [.. starts, .. narrow ? new[] { "-size", "+0" } : []];
        if (executes < 0)
            return Find(search, scope, input);
        var command = args[(executes + 1)..];
        if (!command.Any(c => c.Contains("{}", StringComparison.Ordinal)))
            command.Add("{}");
        return Find([.. search, "-exec", .. command.Where(c => c is not (";" or "+")), ";"], scope, input);
    }

    // ---- disks --------------------------------------------------------------------------------

    private static readonly string[] Disks = ["sd", "nvme", "vd", "hd", "xvd", "mmcblk", "disk", "rdisk", "mapper/", "md", "dm-", "loop", "nbd", "block/"];

    private static Harm DiskAt(string target, Scope scope)
    {
        var path = Resolved(target, scope);
        if (!path.StartsWith("/dev/", StringComparison.Ordinal))
            return BashMarks.Unsure(path[..1]) ? Harm.Unknown : Harm.No;
        var name = path["/dev/".Length..];
        return Disks.Any(d => name.StartsWith(d, StringComparison.Ordinal)) ? Harm.Yes : BashMarks.Unsure(name[..1]) ? Harm.Unknown : Harm.No;
    }

    // decides: whether the command is one for disks, so that a target that is not known may be one.
    private void WritesTo(string target, Scope scope, bool decides)
    {
        if (target.Length == 0)
            return;
        var harm = DiskAt(target, scope);
        if (harm == Harm.Yes)
            Found(AlwaysAskRules.Disk, $"Overwrite {BashMarks.Written(Resolved(target, scope))}");
        else if (harm == Harm.Unknown && decides)
            Unclear();
    }

    private void Disk(string name, List<string> args, Scope scope)
    {
        // Whether an option is there, by its letter among others behind one hyphen or by its name.
        bool Has(string letters, params string[] names) => args.Any(a => IsOption(a) && (a[1] == '-' ? names.Contains(a.Split('=')[0]) : a.AsSpan(1).IndexOfAny(letters) >= 0));
        var operands = args.Where(a => !a.StartsWith('-')).ToList();
        switch (name)
        {
            case "dd" or "dcfldd" or "dc3dd":
                foreach (var arg in args.Where(a => a.StartsWith("of=", StringComparison.Ordinal) || a.StartsWith("hof=", StringComparison.Ordinal)))
                    WritesTo(arg[(arg.IndexOf('=', StringComparison.Ordinal) + 1)..], scope, decides: true);
                if (args.Any(a => a.Length > 0 && a.All(c => BashMarks.Unsure(c.ToString()))))
                    Unclear();
                return;
            case "tee":
                foreach (var operand in operands)
                    WritesTo(operand, scope, decides: false);
                return;
            case "cp" or "mv" or "install" or "ddrescue" or "bmaptool" or "qemu-img":
                foreach (var operand in name == "ddrescue" ? operands.Skip(1).Take(1) : name == "qemu-img" && operands is ["info" or "check" or "compare" or "map" or "measure", ..] ? [] : operands.TakeLast(1))
                    WritesTo(operand, scope, decides: false);
                return;
            case "pv":
                foreach (var file in Given(args, "-o", "--output"))
                    WritesTo(file, scope, decides: false);
                return;
            case "zpool" when operands.Any(o => o is "create" or "add" or "replace" or "attach" or "labelclear"):
                // A pool's disks may stand without their folder.
                foreach (var operand in operands.Where(o => !o.Contains('/', StringComparison.Ordinal) && Disks.Any(d => o.StartsWith(d, StringComparison.Ordinal))))
                    WritesTo("/dev/" + operand, scope, decides: true);
                break;
        }

        // An action stands behind options whose values are not told apart from it here, so it is looked for among all words.
        bool Acts(params string[] actions) => operands.Any(actions.Contains);
        var writes = name switch
        {
            "mkfs" or "mke2fs" or "mkswap" or "mkntfs" or "mkdosfs" or "mkexfatfs" or "blkdiscard" or "shred" or "pvcreate" => true,
            "wipefs" => Has("ao", "--all", "--offset"),
            "fdisk" or "cfdisk" => !Has("lxs", "--list", "--list-details", "--getsz"),
            "gdisk" or "cgdisk" => !Has("l"),
            "sfdisk" => !Has("ldJVFs", "--list", "--dump", "--json", "--verify", "--list-free", "--show-size"),
            "sgdisk" => args.Any(a => IsOption(a) && a.Split('=')[0] is not ("-p" or "--print" or "-i" or "--info" or "-v" or "--verify" or "-L" or "--list-types")),
            "parted" => !Has("l", "--list") && !(Acts("print", "unit", "align-check", "help", "version") && !Acts("mklabel", "mktable", "mkpart", "mkpartfs", "rm", "resizepart", "rescue", "set", "name", "toggle", "disk_set", "disk_toggle")),
            "badblocks" => Has("w"),
            "cryptsetup" => Acts("luksFormat", "erase", "luksErase", "reencrypt"),
            "nvme" => Acts("format", "sanitize"),
            "zpool" => Acts("create", "add", "replace", "attach", "labelclear"),
            "mdadm" => Has("C", "--create", "--zero-superblock"),
            _ => name.StartsWith("mkfs.", StringComparison.Ordinal),
        };
        if (writes)
        {
            foreach (var operand in operands)
                WritesTo(operand, scope, decides: true);
        }
    }
}
