using System.Text;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "sh", "bash", "zsh", "dash", "ksh", "mksh", "ash", "rbash", "fish" };

    // Commands that print nothing another could run, and those whose answer is a word of their own and never a path.
    private static readonly HashSet<string> Silent = new(StringComparer.Ordinal)
    {
        "true", "false", ":", "test", "[", "mkdir", "cp", "mv", "ln", "touch", "chmod", "chown", "sleep", "wait", "kill", "exit", "return", "break", "continue", "rmdir", "unlink",
    };

    // Commands that do not fail, and those that say themselves how they ended: "_went" is what they leave there.
    private static readonly HashSet<string> Succeeding = new(StringComparer.Ordinal)
    {
        "true", ":", "echo", "printf", "export", "declare", "typeset", "local", "readonly", "unset", "set", "shopt", "trap",
    };

    private static readonly HashSet<string> Deciding = new(StringComparer.Ordinal) { "cd", "pushd", "test", "[", "eval", "command", "builtin", "getopts" };

    private static readonly HashSet<string> Worded = new(StringComparer.Ordinal) { "date", "hostname", "nproc", "uuidgen", "wc" };

    // Commands that give the lines they are given, each as it was, and those that give only some of them.
    private static readonly HashSet<string> Passing = new(StringComparer.Ordinal) { "sort", "uniq", "tac", "shuf" };

    private static readonly HashSet<string> Choosing = new(StringComparer.Ordinal) { "head", "tail", "grep", "egrep", "fgrep", "rg" };

    // Programs that make something else of a text: what they print is no longer what a file or a program of this machine said, and it
    // may be made of the command's own words.
    private static readonly HashSet<string> Changing = new(StringComparer.Ordinal)
    {
        "base64", "base32", "basenc", "xxd", "od", "hexdump", "uudecode", "openssl", "gpg", "gpg2", "age", "gzip", "gunzip", "zcat", "bzip2", "bunzip2", "bzcat", "xz", "unxz", "xzcat", "zstd", "unzstd", "zstdcat", "lz4",
        "brotli", "tr", "rev", "sed", "awk", "gawk", "mawk", "cut", "paste", "fold", "fmt", "iconv", "bc", "dc", "envsubst", "column",
    };

    // ---- running ------------------------------------------------------------------------------

    private string Run(List<string> words, Scope scope, string? input)
    {
        Spend(1 + (words.Count / CopiedAStep));
        _went = null;
        if (words.Count == 0)
            return "";

        var word = BashMarks.Written(words[0]);
        var name = word[(word.LastIndexOf('/') + 1)..];
        List<string> args = words[1..];
        if (name.Contains(BashMarks.Fetched, StringComparison.Ordinal) || IsAddress(word))
        {
            RunsDownload();
            return Unknown;
        }

        if (BashMarks.Unsure(name))
        {
            // One a file or a program of this machine names is as a script of it is, which passes by; any other could be every
            // command there is.
            if (name.Contains(BashMarks.Unknown, StringComparison.Ordinal))
                Unclear();
            return Unknown;
        }

        if (word.Contains('/', StringComparison.Ordinal))
        {
            RunsIfDownload(words[0], scope);
            if (Named(name) && !Rehearsed(args))
                Publishes();
            // One this command wrote is read as it was written, where it is for a shell.
            if (_files.TryGetValue(Resolved(words[0], scope), out var text) && text != Fetched && (!text.StartsWith("#!", StringComparison.Ordinal) || text.Split('\n')[0].Contains("sh", StringComparison.Ordinal)))
                return Shell("bash", [words[0], .. args], scope, input);
            if (text is null && !Rehearsed(args))
            {
                var inside = CopyOf(scope).Apart();
                (inside.Itself, inside.Arguments, inside.Strict) = (words[0], args, false);
                RunsScript(words[0], inside, loaded: false);
            }
        }
        else if (scope.Functions.TryGetValue(name, out var body))
        {
            return _disk.Functions.Contains(body) ? AsLoaded(scope, () => Call(body, args, scope, input)) : Call(body, args, scope, input);
        }
        else if (!Silent.Contains(name))
        {
            RunsIfOnPath(name, scope);
        }

        return Program(name, args, scope, input);
    }

    private string Call(BashNode body, List<string> args, Scope scope, string? input)
    {
        if (_nested >= MostNested)
        {
            Unclear();
            return Unknown;
        }

        _nested++;
        var outer = scope.Arguments;
        scope.Arguments = args;
        var printed = Returned(scope, () => Walk(body, scope, input));
        scope.Arguments = outer;
        _nested--;
        return printed;
    }

    // What "return" ends: a function, or a script that is loaded.
    private string Returned(Scope scope, Func<string> run)
    {
        var outer = (scope.OfTurn, scope.OfLoop, scope.OfCall);
        var left = scope.Apart().OfCall = [];
        var printed = run();
        Rejoined(scope, left, Gone.Return);
        (scope.OfTurn, scope.OfLoop, scope.OfCall) = outer;
        return printed;
    }

    private string Program(string name, List<string> args, Scope scope, string? input)
    {
        var printed = Does(name, args, scope, input);
        if (!Deciding.Contains(name))
            _went = Succeeding.Contains(name) ? true : name == "false" ? false : null;
        return printed;
    }

    // What "test" answers where the command alone decides it: whether a text is empty, that a folder is there, and in a script of the
    // disk, whose arguments are known, whether two texts or numbers are the same.
    private bool? Answer(List<string> words, Scope scope) => words switch
    {
        _ when words.IndexOf("||") is >= 0 and var or => Either(Answer(words[..or], scope), Answer(words[(or + 1)..], scope)),
        _ when words.IndexOf("&&") is >= 0 and var and => !Either(!Answer(words[..and], scope), !Answer(words[(and + 1)..], scope)),
        ["!", .. var rest] => !Answer(rest, scope),
        ["-z", var text] when !BashMarks.Unsure(text) => text.Length == 0,
        ["-n", var text] when !BashMarks.Unsure(text) => text.Length > 0,
        [var text, "=" or "==", ""] when !BashMarks.Unsure(text) => text.Length == 0,
        [var text, "!=", ""] when !BashMarks.Unsure(text) => text.Length > 0,
        ["-d", var folder] when IsThere(Resolved(folder, scope), scope) => true,
        _ when !_ofDisk => null,
        [var text] when !BashMarks.Unsure(text) => text.Length > 0,
        [var one, "=" or "==", var other] => IsAsSaid(one, other),
        [var one, "!=", var other] => !IsAsSaid(one, other),
        [var one, var by, var other] when int.TryParse(one, out var a) && int.TryParse(other, out var b) => by switch
        {
            "-eq" => a == b,
            "-ne" => a != b,
            "-gt" => a > b,
            "-ge" => a >= b,
            "-lt" => a < b,
            "-le" => a <= b,
            _ => null,
        },
        _ => null,
    };

    // What "(( ))" answers in a script of the disk where it asks of one number, or compares two; a name there is that variable's value.
    private bool? Counted(string sum, Scope scope)
    {
        if (!_ofDisk || Sum().Match(sum) is not { Success: true } read || Number(read.Groups["one"].Value) is not { } one)
            return null;
        var by = read.Groups["by"].Value;
        if (by.Length > 0 && Number(read.Groups["other"].Value) is null)
            return null;
        var other = by.Length > 0 ? Number(read.Groups["other"].Value)!.Value : 0;
        var answer = by switch
        {
            "==" => one == other,
            ">" => one > other,
            ">=" => one >= other,
            "<" => one < other,
            "<=" => one <= other,
            _ => one != other,
        };
        return answer != read.Groups["not"].Success;

        int? Number(string word) => int.TryParse(char.IsAsciiDigit(word[0]) ? word : Lookup(word, scope) is { Length: > 0 } value ? value : "0", out var number) ? number : null;
    }

    [GeneratedRegex(@"^\s*(?<not>!(?!=))?\s*(?<one>\w+)\s*(?:(?<by>[=!<>]=|[<>])\s*(?<other>\w+)\s*)?$")]
    private static partial Regex Sum();

    private static bool? Either(bool? one, bool? other) => one == true || other == true ? true : one == false && other == false ? false : null;

    // Whether a text is what another says, which may be a pattern; null where that is not known.
    private static bool? IsAsSaid(string text, string said) =>
        BashMarks.Unsure(text) || BashMarks.Unsure(said) || IsPattern(text) ? null
        : !IsPattern(said) ? BashMarks.Written(text) == BashMarks.Written(said)
        : !PathPattern.NamesMayMeet(text, said) ? false
        : said.Contains(BashMarks.Bracket) ? null : true;

    private string Does(string name, List<string> args, Scope scope, string? input)
    {
        if (Shells.Contains(name))
            return Shell(name, args, scope, input);
        if (name is "command" && args.Count > 1 && args[0] is "-v" or "-V")
            return args[1] + "\n";
        if (name == "runuser" && !args.TakeWhile(a => a != "--").Any(a => a.StartsWith("-u", StringComparison.Ordinal) || a.StartsWith("--user", StringComparison.Ordinal)))
            return SwitchUser(args, scope, input);
        if (RunBy(name, args, scope, input) is { } given)
            return given;
        if (Wrappers.TryGetValue(name, out var wrapper))
            return Through(name, wrapper, args, 0, scope, input);
        if (Fetchers.Contains(name))
            return Fetch(name, args, scope);
        if (LanguageOf(name) is { } language)
            return Language(language, args, scope, input);
        if (Publishing(name, args, scope) is { } published)
            return published;

        Disk(name, args, scope);
        Sources(name, args, scope);
        if (Installers.TryGetValue(name, out var installer))
            Installs(installer, args, scope, input);
        switch (name)
        {
            case "eval":
                var ran = Script(Joined(' ', args), scope, input);
                scope.Sourced |= args.Any(BashMarks.Unsure);
                return ran;
            case "source" or ".":
                return args.Count == 0 ? "" : Source(args, scope, input);
            case "su":
                return SwitchUser(args, scope, input);
            case "ssh" or "autossh":
                return Remote(args, scope, input);
            case "git" or "hub":
                return Git(args, scope, input);
            case "gh":
                return Hosted(args, scope);
            case "jj" when Behind(args, 0, JjOptions) is var jj && args[jj..] is ["git", "push", .. var rest]:
                Pushes("a remote", rest, scope);
                return "";
            case "hg" when Behind(args, 0, HgOptions) is var hg && args[hg..] is ["push", .. var rest]:
                Pushes("a remote", rest, scope);
                return "";
            case "rm" or "srm" or "rimraf":
                Remove(args, scope, always: name == "rimraf");
                return "";
            case "userdel" or "deluser":
                RemoveUser(args);
                return "";
            case "rsync" or "scp":
                Copied(name, args, scope);
                return "";
            case "aws" or "gsutil" or "gcloud" or "rclone" or "s3cmd":
                return Stored(args, scope);
            case "nc" or "ncat" or "netcat" or "telnet" or "lynx" or "links" or "elinks" or "w3m" or "GET" or "lwp-request" when args.Count > 0:
                return Fetched;
            case "find":
                return Find(args, scope, input);
            case "fd" or "fdfind":
                return Fd(args, scope, input);
            case "ls" or "dir" or "vdir" or "eza" or "exa" or "lsd":
                return Listed(args);
            case "xargs" or "parallel":
                return Each(name, args, scope, input);
            case "watch":
                return Script(Joined(' ', args[Behind(args, 0, WatchOptions)..]), CopyOf(scope), input);
            case "at" or "batch":
                return input is null ? "" : Given(input, CopyOf(scope));
            case "tmux":
                return Tmux(args, scope, input);
            case "screen":
                return Screen(args, scope, input);
            case "nix" when args.FindIndex(a => a is "-c" or "--command") is >= 0 and var behind && behind + 1 < args.Count:
                return Run(args[(behind + 1)..], CopyOf(scope), input);
            case "exit":
                scope.Gone = Gone.Exit;
                return "";
            case "return" when scope.OfCall is not null:
                scope.Gone = Gone.Return;
                return "";
            case "break" when scope.OfLoop is not null:
                scope.Gone = Gone.Break;
                return "";
            case "continue" when scope.OfTurn is not null:
                scope.Gone = Gone.Continue;
                return "";
            case "test" or "[":
                _went = Answer(name == "[" && args is [.. var tested, "]"] ? tested : args, scope);
                return "";
            case "mkdir":
                foreach (var folder in Operands(args, FolderOptions).Select(f => Resolved(f, scope)))
                    for (var made = folder; made.Length > 1 && made[0] == '/'; made = made[..made.LastIndexOf('/')])
                        _folders[made] = true;
                return "";
            case "rmdir":
                foreach (var folder in args)
                    _folders[Resolved(folder, scope)] = false;
                return "";
            case "cd" or "pushd":
                Goes(name, args, scope);
                return "";
            case "popd":
                (scope.Directory, scope.Unplaced) = (Unknown, true);
                return "";
            case "getopts":
                // Where no option is left it fails, which ends the loop it stands in.
                _went = scope.Arguments is { } options && !options.Exists(IsOption) ? false : null;
                if (args.Count > 1)
                    scope.Variables[args[1]] = Unknown;
                return "";
            case "read" or "mapfile" or "readarray":
                Read(name, args, scope, input);
                return "";
            case "export" or "declare" or "typeset" or "local" or "readonly":
                // "export $(cat .env)" may set any.
                scope.Sourced |= args.Any(a => BashMarks.Unsure(a) && !a.Contains('=', StringComparison.Ordinal));
                foreach (var set in args.Where(a => !a.StartsWith('-') && a.Contains('=', StringComparison.Ordinal)))
                {
                    var equals = set.IndexOf('=', StringComparison.Ordinal);
                    var variable = set[..equals].TrimEnd('+');
                    scope.Variables[variable] = variable.Length < equals ? Made(Lookup(variable, scope) + set[(equals + 1)..]) : set[(equals + 1)..];
                }

                return "";
            case "unset":
                foreach (var unset in args)
                    scope.Variables[unset] = "";
                return "";
            case "set":
                Sets(args, scope);
                return "";
            case "shift":
                if (scope.Arguments is { Count: > 0 })
                    scope.Arguments = scope.Arguments[(args is [var by] && int.TryParse(by, out var many) ? Math.Clamp(many, 0, scope.Arguments.Count) : 1)..];
                return "";
            case "trap":
                var trapped = args is ["--", ..] ? args[1..] : args;
                if (trapped.Count > 1 && trapped[0].Length > 1)
                    _atEnd.Add((trapped[0], scope, _loading));
                return "";
            case "echo":
                var spoken = args.SkipWhile(a => a is "-n" or "-e" or "-E" or "-ne" or "-en").ToList();
                var said = Joined(' ', spoken) + "\n";
                return args[..^spoken.Count].Any(a => a.Contains('e', StringComparison.Ordinal)) ? BashParser.Unescaped(said) : said;
            case "printf":
                if (args is ["-v", var printed, ..])
                    scope.Variables[printed] = Printed(args[2..]);
                else
                    return Printed(args is ["--", ..] ? args[1..] : args);
                return "";
            case "cat":
                return args.All(IsOption) ? input ?? "" : args.Where(a => !IsOption(a)).Select(a => ContentOf(a, scope, input)).Aggregate("", Both);
            case "tee":
                foreach (var file in args.Where(a => !a.StartsWith('-')))
                    Keep(file, input ?? "", scope, adds: args.Any(a => a is "-a" or "--append" or "-ai" or "-ia"));
                return input ?? "";
            case "pwd":
                return scope.Directory + "\n";
            case "mktemp":
                return NewUnderTmp(args, scope) + "\n";
            case "sed" when input is not null && args is [var put] && PutInFront().Match(put) is { Success: true } front:
                return string.Concat(Lines(input).Select(line => front.Groups[2].Value + line + "\n"));
            case "which" or "type":
                return (args.LastOrDefault() ?? "") + "\n";
            case "whoami" or "logname":
                return _place.Home[(_place.Home.LastIndexOf('/') + 1)..] + "\n";
            case "dirname" or "basename" when args.Where(a => a != "--").ToList() is [var path] && !BashMarks.Unsure(path):
                return (name == "basename" ? path[(path.TrimEnd('/').LastIndexOf('/') + 1)..] : path.TrimEnd('/').LastIndexOf('/') is var slash and >= 0 ? path[..Math.Max(slash, 1)] : ".") + "\n";
            case "realpath" or "readlink" when args.LastOrDefault() is { } linked && !linked.StartsWith('-'):
                return Resolved(linked, scope) + "\n";
        }

        if (name is "cp" or "mv" or "install" or "ln")
            Moved(name, args, scope);
        if (name is "gunzip" or "gzip" or "unxz" or "xz" or "bunzip2" or "bzip2" or "unzstd" or "zstd")
            Unpacked(args, scope);
        if (Silent.Contains(name))
            return "";
        if (Worded.Contains(name))
            return "word\n";
        if (input is not null && Passing.Contains(name))
            return input;
        if (input is not null && Choosing.Contains(name))
            return Chosen(name, args, input);
        if (args.IndexOf("--") is >= 0 and var ends && ends + 1 < args.Count && !IsKnown(name))
            Wrapped(args[(ends + 1)..], scope, input);
        if (Carries(args, scope, input))
            return Fetched;
        return Changing.Contains(name) || (input is not null && input.Trim().Length > 0 && !IsOfMachine(input)) ? Unknown : OfMachine;
    }

    // "s/^/export /", which puts a text in front of each line.
    [GeneratedRegex(@"^s([/|,#])\^\1([\w =]*)\1$")]
    private static partial Regex PutInFront();

    private static readonly Dictionary<string, int> NewOptions = Options("-d --directory -q --quiet -u --dry-run -t", "-p --tmpdir --suffix");

    // The path "mktemp" makes, whose random letters any letters may be.
    private string NewUnderTmp(List<string> args, Scope scope)
    {
        var (folder, isFolder, suffix) = ("", false, "");
        var words = Operands(args, NewOptions, (option, value) =>
        {
            isFolder |= option is "-d" or "--directory";
            folder = option is "-p" or "--tmpdir" ? value ?? "" : folder;
            suffix = option == "--suffix" ? value ?? "" : suffix;
        });
        var name = words.FirstOrDefault() ?? "tmp.XXXXXXXXXX";
        if (folder.Length == 0 && (words.Count == 0 || args.Exists(a => a is "-t" or "-dt" or "-td" or "--tmpdir")))
            folder = Lookup("TMPDIR", scope) is { Length: > 0 } set ? set : "/tmp";
        var end = name.LastIndexOf('X') + 1;
        var from = name[..end].TrimEnd('X').Length;
        var path = Resolved((folder.Length > 0 ? folder.TrimEnd('/') + "/" : "") + name[..from] + new string(BashMarks.Any, end - from) + name[end..] + suffix, scope);
        if (isFolder)
            _folders[path] = true;
        return path;
    }

    // Whether the words a program takes are known here, so that none of them is a command to be run.
    private static bool IsKnown(string name) =>
        NoCommand.Contains(name) || Silent.Contains(name) || Worded.Contains(name) || Passing.Contains(name) || Choosing.Contains(name) || Changing.Contains(name) || Publishers.ContainsKey(name) || Runners.ContainsKey(name) || Installers.ContainsKey(name);

    // What stands behind the "--" of a program nothing is known of may be a command it runs, as it is for "op run --". In which
    // folder is not known. One that cannot be read is no reason to ask: it may as well be a file.
    private void Wrapped(List<string> words, Scope scope, string? input)
    {
        if (BashMarks.Unsure(words[0]))
            return;
        var inside = CopyOf(scope);
        inside.Unplaced = true;
        Run(words, inside, input);
    }

    // The lines of input that "grep" and "head" leave. A row that stands for all there is becomes some name in it, unless all but
    // what is named is left.
    private static string Chosen(string name, List<string> args, string input)
    {
        if (name is not ("head" or "tail") && args.Any(a => IsOption(a) && (a == "--invert-match" || (a[1] != '-' && a.Contains('v', StringComparison.Ordinal)))))
            return input;
        return string.Join('\n', input.Split('\n').Select(line => line.Length > 0 && Everything(line[(line.LastIndexOf('/') + 1)..]) ? line[..(line.LastIndexOf('/') + 1)] + "found" : line));
    }

    // What "ls" prints: each folder's names, which are all that is in it, and what a pattern met.
    private static string Listed(List<string> args)
    {
        var itself = args.Any(a => IsOption(a) && (a == "--directory" || (a[1] != '-' && a.Contains('d', StringComparison.Ordinal))));
        var names = args.Where(a => !IsOption(a)).ToList();
        if (names.Count == 0)
            return itself ? ".\n" : BashMarks.Star + "\n";
        return string.Concat(names.Select(n => (itself || BashMarks.Written(n) != n ? n : BashMarks.Star.ToString()) + "\n"));
    }

    private static readonly Dictionary<string, int> WatchOptions = Options(
        "-b --beep -c --color -C --no-color -d --differences -e --errexit -g --chgexit -p --precise -r --no-rerun -t --no-title -w --no-wrap -x --exec", "-n --interval -q --equexit -s --shotsdir");

    private static readonly Dictionary<string, int> JjOptions = Options("--quiet --no-pager --ignore-working-copy --debug", "-R --repository --at-op --config --config-file --color");

    private static readonly Dictionary<string, int> HgOptions = Options("-q --quiet -v --verbose -y --noninteractive", "-R --repository --cwd --config");

    private static readonly Dictionary<string, int> FolderOptions = Options("-p --parents -v --verbose -Z", "-m --mode --context");

    // The folders the command made, or took away or put something else in the place of.
    private readonly Dictionary<string, bool> _folders = new(StringComparer.Ordinal);

    // Whether a folder is known to be there when the command comes to it.
    private bool IsThere(string path, Scope scope) =>
        !BashMarks.Unsure(path) && (_folders.TryGetValue(path, out var made)
            ? made
            : path is "/" or "/tmp" || (!scope.Away && (Within(_place.Directory, path) || Within(_place.Project, path) || Within(_place.Home, path) || _place.Disk.HasFolder(path) == true)));

    private void Goes(string name, List<string> args, Scope scope)
    {
        var to = args.FirstOrDefault(a => a == "-" || (!a.StartsWith('-') && !(name == "pushd" && a.StartsWith('+'))));
        if (to is null && name == "cd")
        {
            Enter(scope, Lookup("HOME", scope));
            _went = true;
            return;
        }

        // The folder before, or one of those kept by "pushd", which "+1" names.
        if (to is null or "-")
        {
            (scope.Directory, scope.Unplaced, _went) = (Unknown, true, null);
            return;
        }

        // With CDPATH a name is looked for in other folders first.
        var elsewhere = !(to.StartsWith('/') || to.StartsWith('.')) && Lookup("CDPATH", scope).Length > 0 && !scope.Sourced;
        var from = (scope.Directory, scope.Unplaced);
        Enter(scope, to);
        scope.Unplaced |= elsewhere;

        // A folder that is not known to be there may not be, and the shell stays where it was.
        var there = IsThere(scope.Directory, scope) ? 0 : Taken(2);
        _went = there is { } way ? way == 0 : null;
        if (_went is { } went && !BashMarks.Unsure(scope.Directory))
            _folders.TryAdd(scope.Directory, went);
        if (_went == false)
            (scope.Directory, scope.Unplaced) = from;
        else if (_went is null)
            (scope.Directory, scope.Unplaced) = (Unknown, true);
    }

    // "set -e -o pipefail a b": what stands behind the options is the script's arguments.
    private static void Sets(List<string> args, Scope scope)
    {
        var at = 0;
        for (; at < args.Count && args[at].Length > 0 && args[at][0] is '-' or '+'; at++)
        {
            if (args[at].Contains('e', StringComparison.Ordinal) || (args[at][^1] == 'o' && at + 1 < args.Count && args[at + 1] == "errexit"))
                scope.Strict = args[at][0] == '-';
            if (args[at] is "--" or "-")
            {
                scope.Arguments = args[(at + 1)..];
                return;
            }

            if (args[at][^1] == 'o' && at + 1 < args.Count && !(args[at + 1].Length > 0 && args[at + 1][0] is '-' or '+'))
                at++;
        }

        if (at < args.Count)
            scope.Arguments = args[at..];
    }

    private static void Read(string name, List<string> args, Scope scope, string? input)
    {
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (!args[i].StartsWith('-'))
                names.Add(args[i]);
            else if (args[i][^1] is 'p' or 't' or 'n' or 'N' or 'd' or 'u' or 'i' or 's' && name == "read" && args[i][^1] != 's')
                i++;
            else if (args[i][^1] is 'd' or 'n' or 'O' or 's' or 'u' or 'C' or 'c' && name != "read")
                i++;
        }

        var unknown = input?.Contains(BashMarks.Fetched, StringComparison.Ordinal) == true ? Fetched : Unknown;
        var known = input is not null && !BashMarks.Unsure(input);
        if (name != "read")
        {
            scope.Arrays[names.FirstOrDefault() ?? "MAPFILE"] = known ? Lines(input!) : [unknown];
            return;
        }

        if (names.Count == 0)
            names.Add("REPLY");
        var line = known ? input!.Split('\n')[0] : unknown;
        var parts = names.Count == 1 ? [line] : line.Split([' ', '\t'], names.Count, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < names.Count; i++)
            scope.Variables[names[i]] = known ? i < parts.Length ? parts[i] : "" : unknown;
    }

    private string Printed(List<string> args)
    {
        if (args.Count == 0)
            return "";
        var format = BashParser.Unescaped(args[0]);
        var values = args[1..];
        var text = new StringBuilder();
        var next = 0;
        do
        {
            Spend();
            for (var i = 0; i < format.Length && text.Length < MostText; i++)
            {
                if (format[i] != '%' || i + 1 == format.Length)
                {
                    text.Append(format[i]);
                    continue;
                }

                i++;
                if (format[i] == '%')
                {
                    text.Append('%');
                    continue;
                }

                while (i < format.Length - 1 && !char.IsAsciiLetter(format[i]))
                    i++;
                if (next < values.Count)
                    text.Append(format[i] == 'b' ? BashParser.Unescaped(values[next]) : values[next]);
                next++;
            }
        }
        while (next > 0 && next < values.Count && text.Length < MostText);
        return Made(text.ToString());
    }
}
