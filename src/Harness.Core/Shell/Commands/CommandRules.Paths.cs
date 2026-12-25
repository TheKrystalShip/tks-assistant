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

    // Whether deleting the path with all in it takes a system folder or a home.
    private bool Protected(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (parts.Count > 0 && Everything(parts[^1]))
            parts.RemoveAt(parts.Count - 1);
        if (parts.Count == 0)
            return true;

        path = "/" + string.Join('/', parts);
        if (Within(_place.Home, path))
            return true;
        if (_place.Home.Trim('/').Length > 0 && path.StartsWith(_place.Home.TrimEnd('/') + "/", StringComparison.Ordinal))
            return false;
        if (path.StartsWith(_place.Project.TrimEnd('/') + "/", StringComparison.Ordinal) && _place.Project.Count(c => c == '/') > 1)
            return false;

        // A pattern for the top of the tree may meet any of its folders.
        if (parts[0].AsSpan().IndexOfAny(BashMarks.Star, BashMarks.Any, BashMarks.Bracket) >= 0)
            return parts.Count == 1 && OfTheSystem.Concat(Holding).Any(name => Meets(parts[0], name));
        if (OfTheSystem.Contains(parts[0]))
            return !(parts is ["var", "tmp", _, ..] or ["var", "www", _, _, ..] or ["dev", "shm", _, ..]);
        return Holding.Contains(parts[0]) && (parts.Count == 1 || (parts.Count == 2 && parts[0] is "home" or "Users"));
    }

    private static bool Within(string path, string folder) =>
        path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static bool Meets(string pattern, string name)
    {
        // The first characters before the pattern's own decide; what follows it is taken to fit.
        var fixedPart = pattern.AsSpan().IndexOfAny(BashMarks.Star, BashMarks.Any, BashMarks.Bracket);
        return name.StartsWith(pattern[..fixedPart], StringComparison.Ordinal);
    }

    private Harm HarmOf(string target, Scope scope)
    {
        var path = Resolved(target, scope);
        if (!BashMarks.Unsure(path))
            return Protected(path) ? Harm.Yes : Harm.No;

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path.StartsWith('/'))
        {
            // What is not known stands within a known folder: it may be empty, or the name of something in it.
            var without = "/" + string.Join('/', parts.Where(p => !p.All(c => BashMarks.Unsure(c.ToString()))));
            var with = "/" + string.Join('/', parts.Select(p => BashMarks.Unsure(p) ? "some" : p));
            return Protected(without) || Protected(with) ? Harm.Unknown : Harm.No;
        }

        // Its start is not known. A name within it is no system folder, unless it is named as one.
        var known = parts.SkipWhile(BashMarks.Unsure).ToList();
        if (known.Count == 0 || known.All(Everything))
            return Harm.Unknown;
        return BashMarks.Unsure(target[..1]) && Protected("/" + string.Join('/', known.Select(p => BashMarks.Unsure(p) ? "some" : p))) ? Harm.Unknown : Harm.No;
    }

    private void Deletes(string target, Scope scope)
    {
        switch (HarmOf(target, scope))
        {
            case Harm.Unknown:
                Unclear();
                break;
            case Harm.Yes:
                var path = BashMarks.Written(Resolved(target, scope));
                var home = _place.Home.TrimEnd('/');
                Found(AlwaysAskRules.Delete, path == home || (path.StartsWith(home + "/", StringComparison.Ordinal) && !Within(path, _place.Home + "/x"))
                    ? "Delete your home folder" : $"Delete {path}");
                break;
        }
    }

    // ---- deleting -----------------------------------------------------------------------------

    private void Remove(List<string> args, Scope scope)
    {
        var (recursive, unsure, ended) = (false, false, false);
        var targets = new List<string>();
        foreach (var arg in args)
        {
            if (!ended && arg == "--")
                ended = true;
            else if (!ended && arg.Length > 1 && arg[0] == '-')
                recursive |= arg[1] == '-' ? arg.Length > 3 && "--recursive".StartsWith(arg, StringComparison.Ordinal) : arg.AsSpan().IndexOfAny('r', 'R') >= 0;
            else
                targets.Add(arg);
            unsure |= !ended && arg == Unknown;
        }

        foreach (var target in targets)
        {
            // Without -r only files go, so it matters where every file of a folder does.
            if (recursive || Everything(target[(target.LastIndexOf('/') + 1)..]))
                Deletes(target, scope);
            else if (unsure && HarmOf(target, scope) == Harm.Yes)
                Unclear();
        }
    }

    // Tests of find that leave out more than a kind of file.
    private static readonly HashSet<string> Broad = new(StringComparer.Ordinal)
    {
        "-type", "-xtype", "-mindepth", "-maxdepth", "-depth", "-d", "-xdev", "-mount", "-print", "-print0", "-ls", "-delete", "-follow", "-noleaf", "-true", "-o", "-or", "-a", "-and",
        "-exec", "-execdir", "-ok", "-okdir", "-ignore_readdir_race", "-warn", "-nowarn",
    };

    private string Find(List<string> args, Scope scope, string? input)
    {
        var at = 0;
        while (at < args.Count && args[at] is "-H" or "-L" or "-P")
            at++;
        var starts = new List<string>();
        for (; at < args.Count && !args[at].StartsWith('-') && args[at] is not ("(" or "!"); at++)
            starts.Add(args[at]);
        if (starts.Count == 0)
            starts.Add(".");

        var narrow = false;
        var deletes = false;
        var commands = new List<List<string>>();
        for (; at < args.Count; at++)
        {
            if (args[at] is "-exec" or "-execdir" or "-ok" or "-okdir")
            {
                var end = args.FindIndex(at, a => a is ";" or "+");
                commands.Add(args[(at + 1)..(end < 0 ? args.Count : end)]);
                at = end < 0 ? args.Count : end;
            }
            else
            {
                deletes |= args[at] == "-delete";
                narrow |= args[at].StartsWith('-') && !Broad.Contains(args[at]);
            }
        }

        // One that looks for something finds what lies within; one that does not finds the folder itself first.
        var found = starts.Select(s => narrow ? s.TrimEnd('/') + "/found" : s).ToList();
        if (deletes && !narrow)
        {
            foreach (var start in starts)
                Deletes(start, scope);
        }

        foreach (var command in commands)
        {
            if (!narrow && command is ["rm" or "/bin/rm" or "/usr/bin/rm", ..])
            {
                foreach (var start in starts)
                    Deletes(start, scope);
                continue;
            }

            foreach (var each in found)
                Run([.. command.Select(c => c.Replace("{}", each, StringComparison.Ordinal))], scope.Copy(), input);
        }

        return string.Concat(found.Select(f => f + "\n"));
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
        bool Has(params string[] options) => args.Any(options.Contains);
        var operands = args.Where(a => !a.StartsWith('-')).ToList();
        if (name == "dd")
        {
            foreach (var arg in args.Where(a => a.StartsWith("of=", StringComparison.Ordinal)))
                WritesTo(arg[3..], scope, decides: true);
            if (args.Contains(Unknown))
                Unclear();
            return;
        }

        if (name is "tee" or "cp" or "mv" or "install")
        {
            foreach (var operand in name == "tee" ? operands : operands.TakeLast(1))
                WritesTo(operand, scope, decides: false);
            return;
        }

        var writes = name switch
        {
            "mkfs" or "mke2fs" or "mkswap" or "blkdiscard" or "shred" or "pvcreate" => true,
            "wipefs" => Has("-a", "--all", "-o", "--offset", "-af", "-fa"),
            "fdisk" or "cfdisk" => !Has("-l", "--list", "-x", "-s"),
            "sfdisk" => !Has("-l", "--list", "-d", "--dump", "-J", "--json", "-V", "--verify"),
            "sgdisk" => !Has("-p", "--print", "-i", "--info", "-v", "--verify"),
            "parted" => !Has("-l", "--list") && !operands.Contains("print"),
            "badblocks" => Has("-w", "-wsv", "-wv"),
            "cryptsetup" => operands is ["luksFormat" or "erase" or "luksErase" or "reencrypt", ..],
            "nvme" => operands is ["format" or "sanitize", ..],
            "zpool" => operands is ["create" or "add" or "labelclear", ..],
            "mdadm" => Has("--create", "-C", "--zero-superblock"),
            _ => name.StartsWith("mkfs.", StringComparison.Ordinal),
        };
        if (writes)
        {
            foreach (var operand in operands)
                WritesTo(operand, scope, decides: true);
        }
    }
}
