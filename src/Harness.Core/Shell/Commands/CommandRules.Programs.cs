using System.Text;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    /// <summary>A command that runs another, given after its own options.</summary>
    /// <param name="Options">Its options, each with how many values follow it.</param>
    /// <param name="Before">How many words of its own stand before the command.</param>
    /// <param name="Sets">Whether <c>NAME=value</c> before the command sets a variable of it.</param>
    /// <param name="Enters">The option that names the folder the command runs in.</param>
    /// <param name="Shell">Whether it is a shell when no command is given.</param>
    private sealed record Wrapper(
        Dictionary<string, int> Options, int Before = 0, bool Sets = false, string[]? Enters = null, bool Shell = false);

    private static Dictionary<string, int> Options(string without, string with = "")
    {
        var options = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var option in without.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            options[option] = 0;
        foreach (var option in with.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            options[option] = 1;
        return options;
    }

    private static readonly Dictionary<string, Wrapper> Wrappers = new(StringComparer.Ordinal)
    {
        ["env"] = new(Options("-i --ignore-environment -0 --null -v --debug", "-u --unset -C --chdir"), Sets: true, Enters: ["-C", "--chdir"]),
        ["sudo"] = new(
            Options("-A -b -E -H -i -k -K -n -P -S -s --login --shell --non-interactive --preserve-env --set-home --stdin --askpass --background",
                "-u --user -g --group -D --chdir -p --prompt -C -h --host -r --role -t --type -T -R --chroot"),
            Sets: true, Enters: ["-D", "--chdir"], Shell: true),
        ["doas"] = new(Options("-n -s -L", "-u -C"), Shell: true),
        ["pkexec"] = new(Options("--disable-internal-agent", "--user")),
        ["builtin"] = new(Options("")),
        ["command"] = new(Options("-p -v -V")),
        ["exec"] = new(Options("-c -l", "-a")),
        ["time"] = new(Options("-p -v -a --verbose --append --portability", "-f -o --format --output")),
        ["timeout"] = new(Options("--foreground --preserve-status --verbose -v -f -p", "-k --kill-after -s --signal"), Before: 1),
        ["nice"] = new(Options("", "-n --adjustment")),
        ["ionice"] = new(Options("-t --ignore", "-c --class -n --classdata")),
        ["nohup"] = new(Options("")),
        ["setsid"] = new(Options("-f --fork -c --ctty -w --wait")),
        ["stdbuf"] = new(Options("", "-i --input -o --output -e --error")),
        ["unbuffer"] = new(Options("-p")),
        ["strace"] = new(Options("-f -ff -c -C -t -tt -T -v -y", "-o -e -p -s -u")),
        ["taskset"] = new(Options("-c --cpu-list -a"), Before: 1),
        ["flock"] = new(Options("-s -x -e -n -u -o -F --shared --exclusive --nonblock --close", "-w --timeout -E --conflict-exit-code"), Before: 1),
        ["systemd-run"] = new(
            Options("--user --system --scope --pty --pipe --wait --collect --quiet --no-block --same-dir -t -P -G -q -d", "-p --property -u --unit --uid --gid -E --setenv --slice --description")),
        ["runuser"] = new(Options("-l --login -m -p --preserve-environment", "-u --user -g --group -G"), Shell: true),
        ["chroot"] = new(Options("--skip-chdir", "--userspec --groups"), Before: 1, Shell: true),
        ["busybox"] = new(Options("")),
        ["toybox"] = new(Options("")),
        ["npx"] = new(Options("-y --yes --no -q --quiet", "-p --package -c --call")),
        ["bunx"] = new(Options("--bun")),
        ["uvx"] = new(Options("", "--from --with -p --python")),
    };

    // A command that runs another after a word of its own: "uv run", "npm exec".
    private static readonly Dictionary<string, string[]> Runners = new(StringComparer.Ordinal)
    {
        ["uv"] = ["run"], ["poetry"] = ["run"], ["pipx"] = ["run"], ["pipenv"] = ["run"], ["pdm"] = ["run"], ["hatch"] = ["run"], ["bundle"] = ["exec"],
        ["npm"] = ["exec", "x"], ["pnpm"] = ["exec", "dlx"], ["yarn"] = ["exec", "dlx"], ["mise"] = ["exec", "x"], ["corepack"] = ["npm", "pnpm", "yarn"],
    };

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "sh", "bash", "zsh", "dash", "ksh", "mksh", "ash", "rbash", "fish" };

    private static readonly HashSet<string> Fetchers = new(StringComparer.Ordinal) { "curl", "wget", "aria2c", "http", "https", "xh", "fetch" };

    // Languages whose program may be given as text or read from what comes in, with the options that hold it.
    private static readonly Dictionary<string, string> Languages = new(StringComparer.Ordinal)
    {
        ["python"] = "cm", ["perl"] = "eE", ["ruby"] = "e", ["node"] = "ep", ["bun"] = "ep", ["deno"] = "", ["php"] = "r", ["lua"] = "e", ["Rscript"] = "e", ["pwsh"] = "c",
    };

    // Commands that print nothing another could run, and those whose answer is a word of their own and never a path.
    private static readonly HashSet<string> Silent = new(StringComparer.Ordinal)
    {
        "true", "false", ":", "test", "[", "mkdir", "cp", "mv", "ln", "touch", "chmod", "chown", "sleep", "wait", "kill", "exit", "return", "break", "continue", "rmdir", "unlink",
    };

    private static readonly HashSet<string> Worded = new(StringComparer.Ordinal) { "date", "hostname", "uname", "nproc", "uuidgen", "wc" };

    // Commands that give some of the lines they are given, each as it was.
    private static readonly HashSet<string> Choosing = new(StringComparer.Ordinal) { "sort", "uniq", "head", "tail", "tac", "shuf", "grep", "egrep", "fgrep", "rg" };

    // ---- running ------------------------------------------------------------------------------

    private string Run(List<string> words, Scope scope, string? input)
    {
        if (++_steps > MostSteps)
            throw new TooMuchException();
        if (words.Count == 0)
            return "";

        var word = BashMarks.Written(words[0]);
        var name = word[(word.LastIndexOf('/') + 1)..];
        List<string> args = words[1..];
        if (name.Contains(BashMarks.Fetched, StringComparison.Ordinal))
        {
            RunsDownload();
            return Unknown;
        }

        if (BashMarks.Unsure(name))
        {
            // One read from a file is a script's, which passes by; any other could be every command there is.
            if (name.Contains(BashMarks.Unknown, StringComparison.Ordinal))
                Unclear();
            return Unknown;
        }

        if (word.Contains('/', StringComparison.Ordinal))
        {
            if (_files.GetValueOrDefault(Resolved(word, scope)) == Fetched)
                RunsDownload();
            if (Named(name) && !Rehearsed(args))
                Publishes();
        }
        else if (scope.Functions.TryGetValue(name, out var body))
        {
            return Call(body, args, scope, input);
        }
        else if (_files.Any(f => f.Value == Fetched && f.Key.EndsWith("/" + name, StringComparison.Ordinal)))
        {
            RunsDownload();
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
        var printed = Walk(body, scope, input);
        scope.Arguments = outer;
        _nested--;
        return printed;
    }

    private string Program(string name, List<string> args, Scope scope, string? input)
    {
        if (Shells.Contains(name))
            return Shell(args, scope, input);
        if (name is "command" && args.Count > 1 && args[0] is "-v" or "-V")
            return args[1] + "\n";
        if (Wrappers.TryGetValue(name, out var wrapper))
            return Through(name, wrapper, args, 0, scope, input);
        if (Runners.TryGetValue(name, out var words) && args.Count > 1 && words.Contains(args[0]))
            return name == "corepack" ? Run(args, scope, input) : Through(name, new Wrapper(Options("--")), args, 1, scope, input);
        if (Fetchers.Contains(name))
            return Fetch(name, args, scope);
        if (Languages.ContainsKey(name.TrimEnd("0123456789.".ToCharArray())))
            return Language(name.TrimEnd("0123456789.".ToCharArray()), args, scope, input);
        if (Publishing(name, args))
        {
            Publishes();
            return Unknown;
        }

        Disk(name, args, scope);
        switch (name)
        {
            case "eval":
                var ran = Script(string.Join(' ', args), scope, input);
                scope.Sourced |= args.Any(BashMarks.Unsure);
                return ran;
            case "source" or ".":
                return args.Count == 0 ? "" : Source(args, scope, input);
            case "su":
                return SwitchUser(args, scope, input);
            case "ssh":
                return Remote(args, scope, input);
            case "git":
                return Git(args, scope, input);
            case "rm":
                Remove(args, scope);
                return "";
            case "find":
                return Find(args, scope, input);
            case "xargs" or "parallel":
                return Each(name, args, scope, input);
            case "watch":
                return Script(string.Join(' ', args.SkipWhile(a => a.StartsWith('-') || double.TryParse(a, out _))), scope, input);
            case "cd" or "pushd":
                var folder = args.FirstOrDefault(a => a == "-" || !a.StartsWith('-'));
                scope.Directory = folder == "-" ? Unknown : Resolved(folder ?? Lookup("HOME", scope), scope);
                return "";
            case "popd":
                scope.Directory = Unknown;
                return "";
            case "read" or "mapfile" or "readarray":
                Read(name, args, scope, input);
                return "";
            case "export" or "declare" or "typeset" or "local" or "readonly":
                foreach (var set in args.Where(a => !a.StartsWith('-') && a.Contains('=', StringComparison.Ordinal)))
                    scope.Variables[set[..set.IndexOf('=', StringComparison.Ordinal)]] = set[(set.IndexOf('=', StringComparison.Ordinal) + 1)..];
                return "";
            case "unset":
                foreach (var unset in args)
                    scope.Variables[unset] = "";
                return "";
            case "set":
                if (args.IndexOf("--") is >= 0 and var ends)
                    scope.Arguments = args[(ends + 1)..];
                return "";
            case "shift":
                if (scope.Arguments is { Count: > 0 })
                    scope.Arguments.RemoveAt(0);
                return "";
            case "trap":
                if (args.Count > 1 && args[0].Length > 1)
                    _atEnd.Add((args[0], scope));
                return "";
            case "echo":
                var spoken = args.SkipWhile(a => a is "-n" or "-e" or "-E" or "-ne" or "-en");
                return string.Join(' ', spoken) + "\n";
            case "printf":
                return Printed(args);
            case "cat":
                return args.All(a => a.StartsWith('-')) ? input ?? "" : string.Concat(args.Where(a => a == "-" || !a.StartsWith('-')).Select(a => ContentOf(a, scope, input)));
            case "tee":
                foreach (var file in args.Where(a => !a.StartsWith('-')))
                    Keep(file, input ?? "", scope);
                return input ?? "";
            case "pwd":
                return scope.Directory + "\n";
            case "mktemp":
                return "/tmp/tmp.new\n";
            case "which" or "type":
                return (args.LastOrDefault() ?? "") + "\n";
            case "whoami" or "logname":
                return _place.Home[(_place.Home.LastIndexOf('/') + 1)..] + "\n";
            case "dirname" or "basename" when args is [var path] && !BashMarks.Unsure(path):
                return (name == "basename" ? path[(path.TrimEnd('/').LastIndexOf('/') + 1)..] : path.TrimEnd('/').LastIndexOf('/') is var slash and >= 0 ? path[..Math.Max(slash, 1)] : ".") + "\n";
            case "realpath" or "readlink" when args.LastOrDefault() is { } linked && !linked.StartsWith('-'):
                return Resolved(linked, scope) + "\n";
            case "ls" when !args.Any(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('d', StringComparison.Ordinal)):
                return "found\n";
        }

        if (name is "cp" or "mv" or "install")
            Moved(args, scope);
        if (Silent.Contains(name))
            return "";
        if (Worded.Contains(name))
            return "word\n";
        if (Choosing.Contains(name) && input is not null)
            return input;
        return Carries(args, scope, input) ? Fetched : Unknown;
    }

    // Whether what a command prints is made of something from the network: what it was given, or a file it names.
    private bool Carries(List<string> args, Scope scope, string? input) =>
        input?.Contains(BashMarks.Fetched, StringComparison.Ordinal) == true || args.Any(a => _files.GetValueOrDefault(Resolved(a, scope)) == Fetched);

    // The command given to another. An option it does not know is read both ways, with a value and without one.
    private string Through(string name, Wrapper wrapper, List<string> args, int from, Scope scope, string? input)
    {
        if (++_steps > MostSteps)
            throw new TooMuchException();
        var folder = scope.Directory;
        var set = new List<(string Name, string? Value)>();
        var at = from;
        for (; at < args.Count; at++)
        {
            var arg = args[at];
            if (arg == "--")
            {
                at++;
                break;
            }

            if (name == "env" && arg is "-")
                continue;
            if (!arg.StartsWith('-') || arg == "-")
                break;
            if (name == "env" && (arg is "-S" or "--split-string" || arg.StartsWith("--split-string=", StringComparison.Ordinal)) && at + 1 <= args.Count)
            {
                var split = arg.Contains('=', StringComparison.Ordinal) ? [arg[(arg.IndexOf('=', StringComparison.Ordinal) + 1)..], .. args[(at + 1)..]] : args[(at + 1)..];
                return Script(string.Join(' ', split), scope, input);
            }

            if (name is "npx" && arg is "-c" or "--call" && at + 1 < args.Count)
                return Script(args[at + 1], scope, input);
            var values = ValuesOf(arg, wrapper.Options);
            if (values is null && at + 1 < args.Count && !args[at + 1].StartsWith('-'))
                Through(name, wrapper, args, at + 2, scope.Copy(), input);
            if (values == 1 && at + 1 < args.Count)
            {
                at++;
                if (wrapper.Enters?.Contains(arg) == true)
                    folder = Resolved(args[at], scope);
            }
        }

        if (wrapper.Sets)
        {
            for (; at < args.Count && args[at].IndexOf('=', StringComparison.Ordinal) is > 0 and var equals; at++)
            {
                var variable = args[at][..equals];
                set.Add((variable, scope.Variables.GetValueOrDefault(variable)));
                scope.Variables[variable] = args[at][(equals + 1)..];
            }
        }

        at += wrapper.Before;
        var inside = folder == scope.Directory ? scope : scope.Copy();
        inside.Directory = folder;
        var printed = at < args.Count ? Run(args[at..], inside, input)
            : wrapper.Shell && input is not null ? Given(input, scope)
            : name == "nohup" || name == "exec" ? "" : Unknown;
        foreach (var (variable, value) in set)
        {
            if (value is null)
                scope.Variables.Remove(variable);
            else
                scope.Variables[variable] = value;
        }

        return printed;
    }

    // How many words after an option are its value; null for an option that is not known.
    private static int? ValuesOf(string option, Dictionary<string, int> options)
    {
        if (options.TryGetValue(option, out var values))
            return values;
        if (option.StartsWith("--", StringComparison.Ordinal))
            return option.Contains('=', StringComparison.Ordinal) ? 0 : null;
        for (var i = 1; i < option.Length; i++)
        {
            if (!options.TryGetValue($"-{option[i]}", out values))
                // "nice -10" and "timeout -5" give a number as the option itself.
                return char.IsAsciiDigit(option[i]) ? 0 : null;
            if (values == 1)
                return i == option.Length - 1 ? 1 : 0;
        }

        return 0;
    }

    // ---- scripts ------------------------------------------------------------------------------

    private string Shell(List<string> args, Scope scope, string? input)
    {
        var (asText, fromInput) = (false, false);
        var at = 0;
        for (; at < args.Count && args[at].Length > 1 && args[at][0] is '-' or '+'; at++)
        {
            var option = args[at];
            if (option == "--")
            {
                at++;
                break;
            }

            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                if (option is "--rcfile" or "--init-file")
                    at++;
                continue;
            }

            // Read and not run.
            if (option[0] == '-' && option.Contains('n', StringComparison.Ordinal))
                return "";
            asText |= option[0] == '-' && option.Contains('c', StringComparison.Ordinal);
            fromInput |= option.Contains('s', StringComparison.Ordinal);
            if (option[^1] is 'o' or 'O')
                at++;
        }

        if (at < args.Count && args[at] == "-" && !asText)
            at++;
        var inside = scope.Copy();
        if (asText)
        {
            if (at >= args.Count)
                return "";
            inside.Arguments = at + 2 <= args.Count ? args[Math.Min(at + 2, args.Count)..] : [];
            return Script(args[at], inside, input);
        }

        if (at >= args.Count || fromInput)
            return input is null ? "" : Given(input, inside);
        inside.Arguments = args[(at + 1)..];
        return RunFile(args[at], args[(at + 1)..], inside, input);
    }

    // A script that comes in as a command's input. One that a file holds passes by as the file itself would.
    private string Given(string input, Scope scope) => input.Trim() == OfFile ? Unknown : Script(input, scope, null);

    private string RunFile(string file, List<string> args, Scope scope, string? input)
    {
        if (file.Contains(BashMarks.Fetched, StringComparison.Ordinal))
        {
            RunsDownload();
            return Unknown;
        }

        var content = ContentOf(file, scope, input);
        if (content.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload();
        else if (content.Trim() != OfFile)
            return Script(content, scope, null);
        else if (BashMarks.Unsure(file) && _files.ContainsValue(Fetched))
            Unclear();
        else if (Named(BashMarks.Written(file)[(file.LastIndexOf('/') + 1)..]) && !Rehearsed(args))
            Publishes();
        return Unknown;
    }

    private string Source(List<string> args, Scope scope, string? input)
    {
        var content = ContentOf(args[0], scope, input);
        if (args[0].Contains(BashMarks.Fetched, StringComparison.Ordinal) || content.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload();
        else if (content.Trim() != OfFile)
            Script(content, scope, null);
        scope.Sourced = true;
        return "";
    }

    private string Language(string name, List<string> args, Scope scope, string? input)
    {
        var holds = Languages[name];
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Length > 1 && arg[0] == '-')
            {
                var given = arg is "--eval" or "--print" or "-Command" || (arg[1] != '-' && holds.Contains(arg[^1], StringComparison.Ordinal));
                if (!given)
                    continue;
                var program = i + 1 < args.Count ? args[i + 1] : "";
                if (name == "python" && arg[^1] == 'm')
                    return Run(args[(i + 1)..], scope, input);
                if (program.Contains(BashMarks.Fetched, StringComparison.Ordinal))
                    RunsDownload();
                return Carries(args, scope, input) ? Fetched : Unknown;
            }

            if (name is "bun" or "deno" && Publishing(name, args))
            {
                Publishes();
                return Unknown;
            }

            if (arg != "-")
            {
                // A script in another language is not read; that it was downloaded, or publishes by its name, is known without.
                if (ContentOf(arg, scope, input).Contains(BashMarks.Fetched, StringComparison.Ordinal) || arg.Contains(BashMarks.Fetched, StringComparison.Ordinal))
                    RunsDownload();
                else if (Named(arg[(arg.LastIndexOf('/') + 1)..]) && !Rehearsed(args))
                    Publishes();
                return Carries(args, scope, input) ? Fetched : Unknown;
            }
        }

        if (input?.Contains(BashMarks.Fetched, StringComparison.Ordinal) == true)
            RunsDownload();
        return Unknown;
    }

    private string SwitchUser(List<string> args, Scope scope, string? input)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith("--command=", StringComparison.Ordinal))
                return Script(args[i]["--command=".Length..], scope.Copy(), input);
            if ((args[i] == "--command" || (args[i].StartsWith('-') && !args[i].StartsWith("--", StringComparison.Ordinal) && args[i].EndsWith('c'))) && i + 1 < args.Count)
                return Script(args[i + 1], scope.Copy(), input);
        }

        return input is null ? "" : Given(input, scope.Copy());
    }

    private static readonly Dictionary<string, int> SshOptions = Options(
        "-4 -6 -A -a -C -f -G -g -K -k -M -N -n -q -s -T -t -V -v -X -x -Y -y", "-B -b -c -D -E -e -F -I -i -J -L -l -m -O -o -P -p -Q -R -S -W -w");

    // Another machine, of which only what the command says is known.
    private string Remote(List<string> args, Scope scope, string? input)
    {
        var at = 0;
        while (at < args.Count && args[at].StartsWith('-'))
            at += 1 + (ValuesOf(args[at], SshOptions) ?? 0);
        var there = new Scope { Directory = _place.Home, Sourced = true };
        return at + 1 < args.Count ? Script(string.Join(' ', args[(at + 1)..]), there, input) : input is null ? "" : Given(input, there);
    }

    private static readonly Dictionary<string, int> EachOptions = Options(
        "-0 --null -r --no-run-if-empty -t --verbose -p --interactive -x --exit -o -k --keep-order --bar -X -q",
        "-a --arg-file -d --delimiter -E -I -L -n -P -s --max-args --max-procs --max-lines --max-chars -j --jobs");

    // The command run for what comes in: "xargs", and "parallel", whose items may stand after ":::" instead.
    private string Each(string name, List<string> args, Scope scope, string? input)
    {
        var replaced = name == "parallel" ? "{}" : null;
        var at = 0;
        for (; at < args.Count && args[at].StartsWith('-') && args[at].Length > 1; at++)
        {
            if (args[at] is "-I" or "--replace" && at + 1 < args.Count)
                replaced = args[at + 1];
            else if (args[at].StartsWith("-I", StringComparison.Ordinal) || args[at].StartsWith("--replace=", StringComparison.Ordinal))
                replaced = args[at][(args[at][1] == 'I' ? 2 : "--replace=".Length)..];
            else if (args[at] == "-i")
                replaced = "{}";
            if (args[at] is "-a" or "--arg-file")
                input = OfFile;
            at += ValuesOf(args[at], EachOptions) ?? 0;
        }

        var command = args[Math.Min(at, args.Count)..];
        if (name == "parallel" && command.IndexOf(":::") is >= 0 and var stands)
        {
            input = string.Join('\n', command[(stands + 1)..]);
            command = command[..stands];
        }

        var items = input is null ? [Unknown] : Lines(input).SelectMany(l => replaced is null ? l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries) : [l]).Distinct(StringComparer.Ordinal).ToList();
        if (items.Count > MostTurns)
            items = [Unknown];
        if (command.Count == 0)
            return input ?? "";
        if (replaced is null || !command.Any(c => c.Contains(replaced, StringComparison.Ordinal)))
            return Run([.. command, .. items], scope.Copy(), null);
        var printed = "";
        foreach (var item in items)
            printed = Both(printed, Run([.. command.Select(c => c.Replace(replaced, item, StringComparison.Ordinal))], scope.Copy(), null));
        return printed;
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

    private static string Printed(List<string> args)
    {
        if (args.Count == 0)
            return "";
        var format = args[0].Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal);
        var values = args[1..];
        var text = new StringBuilder();
        var next = 0;
        do
        {
            for (var i = 0; i < format.Length; i++)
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
                text.Append(next < values.Count ? values[next] : "");
                next++;
            }
        }
        while (next > 0 && next < values.Count && text.Length < MostText);
        return text.ToString();
    }

    // ---- downloads ----------------------------------------------------------------------------

    // Letters of curl and wget that take no value.
    private const string FetchFlags = "#0123467aBcfgGiIjJkKlLMnNpqrRsSvxZ";

    // What it prints is from the network, and so is the file it writes instead.
    private string Fetch(string name, List<string> args, Scope scope)
    {
        var files = new List<string>();
        var (named, printed) = (name is "wget" or "aria2c", name is not ("wget" or "aria2c"));
        var folder = "";
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? To(char letter, params string[] longer)
            {
                if (longer.FirstOrDefault(l => arg.StartsWith(l + "=", StringComparison.Ordinal)) is { } option)
                    return arg[(option.Length + 1)..];
                if (longer.Contains(arg))
                    return i + 1 < args.Count ? args[++i] : null;
                // "-qO-" and "-fsSLo file": a value stands after its letter or is the next word, and flags may stand before it.
                if (arg.StartsWith("--", StringComparison.Ordinal) || !arg.StartsWith('-') || arg.IndexOf(letter, StringComparison.Ordinal) is not (> 0 and var stands)
                    || !arg[1..stands].All(c => FetchFlags.Contains(c, StringComparison.Ordinal)))
                    return null;
                return stands + 1 < arg.Length ? arg[(stands + 1)..] : i + 1 < args.Count ? args[++i] : null;
            }

            if (name == "wget")
            {
                if (To('O', "--output-document") is { } file)
                {
                    files.Add(file);
                    named = false;
                }
                else if (To('P', "--directory-prefix") is { } prefix)
                {
                    folder = prefix.TrimEnd('/') + "/";
                }
            }
            else if (name == "aria2c")
            {
                if (To('o', "--out") is { } file)
                    files.Add(file);
                else if (To('d', "--dir") is { } prefix)
                    folder = prefix.TrimEnd('/') + "/";
            }
            else if (name == "curl" && ((arg.StartsWith('-') && !arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('O', StringComparison.Ordinal)) || arg is "--remote-name" or "--remote-name-all"))
            {
                (named, printed) = (true, false);
            }
            else if (To('o', "--output") is { } file)
            {
                files.Add(file);
                printed = false;
            }
        }

        if (named)
            files.AddRange(args.Where(a => !a.StartsWith('-') && a.Contains('/', StringComparison.Ordinal)).Select(a => folder + a.Split('?', '#')[0].TrimEnd('/').Split('/')[^1]));
        foreach (var file in files.Where(f => f is not ("-" or "/dev/stdout")))
            Keep(file, Fetched, scope);
        return printed || files.Any(f => f is "-" or "/dev/stdout") ? Fetched : "";
    }

    // A download moved or copied is the download still.
    private void Moved(List<string> args, Scope scope)
    {
        var paths = args.Where(a => !a.StartsWith('-')).ToList();
        if (paths.Count < 2)
            return;
        foreach (var from in paths[..^1].Where(p => _files.GetValueOrDefault(Resolved(p, scope)) == Fetched))
        {
            _files[Resolved(paths[^1], scope)] = Fetched;
            _files[Resolved($"{paths[^1]}/{from[(from.LastIndexOf('/') + 1)..]}", scope)] = Fetched;
        }
    }

    // ---- git and publishing -------------------------------------------------------------------

    private string Git(List<string> args, Scope scope, string? input)
    {
        var folder = scope.Directory;
        var elsewhere = Lookup("GIT_DIR", scope).Length > 0;
        var at = 0;
        for (; at < args.Count && args[at].StartsWith('-'); at++)
        {
            if (args[at] == "-C" && at + 1 < args.Count)
                folder = Resolved(args[++at], new Scope { Directory = folder });
            else if (args[at].StartsWith("--git-dir", StringComparison.Ordinal) || args[at].StartsWith("--work-tree", StringComparison.Ordinal))
                (elsewhere, at) = (true, args[at].Contains('=', StringComparison.Ordinal) ? at : at + 1);
            else if (args[at] is "-c" or "--namespace" or "--config-env" or "--exec-path")
                at++;
        }

        if (at >= args.Count)
            return Unknown;
        var rest = args[(at + 1)..];
        if (BashMarks.Unsure(args[at]))
        {
            Unclear();
            return Unknown;
        }

        switch (args[at])
        {
            case "push":
            case "subtree" when rest.Contains("push"):
            case "lfs" when rest is ["push", ..]:
                if (!rest.Any(a => a is "--dry-run" or "--help" or "-h" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains('n', StringComparison.Ordinal))))
                    Found(AlwaysAskRules.Push, "Push to " + RemoteOf(args[at] == "push" ? rest : []), elsewhere || BashMarks.Unsure(folder) ? null : folder);
                return "";
            case "submodule" when rest.IndexOf("foreach") is >= 0 and var each:
                return Script(string.Join(' ', rest[(each + 1)..].SkipWhile(a => a.StartsWith('-'))), scope.Copy(), input);
            case "bisect" when rest is ["run", ..]:
                return Run(rest[1..], scope.Copy(), input);
            case "rebase" when rest.FindIndex(a => a is "-x" or "--exec") is >= 0 and var executes && executes + 1 < rest.Count:
                return Script(rest[executes + 1], scope.Copy(), input);
            case "rev-parse" when rest.Contains("--show-toplevel"):
                return folder + "\n";
            default:
                return Unknown;
        }
    }

    private static string RemoteOf(List<string> args)
    {
        string? remote = null;
        for (var i = 0; i < args.Count && remote is null; i++)
        {
            if (args[i] is "-o" or "--push-option" or "--receive-pack" or "--exec")
                i++;
            else if (args[i] == "--repo" && i + 1 < args.Count)
                remote = args[i + 1];
            else if (args[i].StartsWith("--repo=", StringComparison.Ordinal))
                remote = args[i]["--repo=".Length..];
            else if (!args[i].StartsWith('-'))
                remote = args[i];
        }

        if (remote is null || BashMarks.Unsure(remote))
            return "a remote";
        // An address may hold a password, so only its host is said.
        if (Uri.TryCreate(remote, UriKind.Absolute, out var address) && address.Host.Length > 0)
            return address.Host;
        return remote.IndexOf('@', StringComparison.Ordinal) is >= 0 and var user ? remote[(user + 1)..].Split(':')[0] : remote;
    }

    private void Publishes() => Found(AlwaysAskRules.Publish, "Publish a package");

    // The name a project gives its own way of publishing: "publish", "publish:npm", "publish-packages.sh".
    private static bool Named(string name) =>
        name.StartsWith("publish", StringComparison.OrdinalIgnoreCase) && (name.Length == "publish".Length || !char.IsAsciiLetter(name["publish".Length]));

    // Whether a call only says what it would do.
    private static bool Rehearsed(List<string> args) => args.Any(a => a is "--dry-run" or "--dryrun" or "--help" or "-h");

    private static readonly HashSet<string> Valued = new(StringComparer.Ordinal)
    {
        "-C", "--prefix", "--filter", "-w", "--workspace", "--cwd", "--dir", "--registry", "--directory", "--project", "--manifest-path", "--config", "--context", "-H", "--host",
    };

    private static bool Publishing(string name, List<string> args)
    {
        if (Rehearsed(args))
            return false;
        var words = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (Valued.Contains(args[i]))
                i++;
            else if (!args[i].StartsWith('-'))
                words.Add(args[i]);
        }

        bool Says(params string[] said) => words.Count >= said.Length && said.Zip(words).All(s => s.First == s.Second);
        return name switch
        {
            "npm" or "pnpm" or "yarn" or "bun" =>
                words.Count > 0 && (Named(words[0]) || (words[0] is "run" or "run-script" && words.Count > 1 && Named(words[1])) || Says("npm", "publish")
                    || (words[0] is "workspace" or "workspaces" or "recursive" or "multi" && words.Any(Named))),
            "make" or "gmake" or "just" or "task" or "rake" => !args.Any(a => a is "-n" or "--just-print" or "--recon") && words.Any(Named),
            "invoke" or "inv" or "nox" or "tox" or "poe" or "mage" or "composer" or "lerna" or "changeset" or "semantic-release" =>
                name == "semantic-release" || words.Any(Named),
            "gradle" or "gradlew" => words.Any(w => w.StartsWith("publish", StringComparison.Ordinal) && !w.EndsWith("ToMavenLocal", StringComparison.Ordinal)),
            "mvn" or "mvnw" => words.Contains("deploy") || words.Contains("release:perform"),
            "cargo" or "poetry" or "uv" or "flit" or "hatch" or "pdm" or "rye" or "maturin" or "deno" or "jsr" or "vsce" or "ovsx" => Says("publish"),
            "dart" or "flutter" => Says("pub", "publish"),
            "twine" or "cabal" => Says("upload"),
            "gem" or "nuget" or "helm" or "docker" or "podman" or "buildah" => Says("push"),
            "dotnet" => Says("nuget", "push"),
            "mix" => Says("hex.publish"),
            "gh" => Says("release", "create"),
            _ => false,
        };
    }
}
