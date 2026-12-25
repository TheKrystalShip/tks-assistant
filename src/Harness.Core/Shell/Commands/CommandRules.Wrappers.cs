namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    /// <summary>A command that runs another, given after its own options.</summary>
    /// <param name="Options">Its options, each with how many values follow it.</param>
    /// <param name="Before">How many words of its own stand before the command.</param>
    /// <param name="Sets">Whether <c>NAME=value</c> before the command sets a variable of it.</param>
    /// <param name="Enters">The options that name the folder the command runs in.</param>
    /// <param name="Moves">The options that take the command to a folder of the other account's; "" for a wrapper that does so by itself.</param>
    /// <param name="Stays">The options that keep the folder where <paramref name="Moves"/> is "".</param>
    /// <param name="Says">The options whose value is the command, as text; they may stand behind the words of <paramref name="Before"/> too.</param>
    /// <param name="Shell">Whether it is a shell when no command is given.</param>
    /// <param name="Away">Whether the command runs in another root, where a path is another folder.</param>
    private sealed record Wrapper(
        Dictionary<string, int> Options, int Before = 0, bool Sets = false, string[]? Enters = null, string[]? Moves = null, string[]? Stays = null,
        string[]? Says = null, bool Shell = false, bool Away = false);

    // The most options of one wrapper that are not known, each of which is read with a value and without.
    private const int MostUnknownOptions = 8;

    private static Dictionary<string, int> Options(string without, string with = "")
    {
        var options = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var option in without.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            options[option] = 0;
        foreach (var option in with.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            options[option] = 1;
        return options;
    }

    private static readonly Wrapper Npx = new(
        Options("-y --yes --no -q --quiet --prefer-offline --prefer-online --offline --ignore-existing --no-install", "-p --package -c --call -w --workspace --registry --userconfig"), Says: ["-c", "--call"]);

    private static readonly Wrapper Bunx = new(Options("--bun --silent --verbose --no-install", "-p --package"));

    private static readonly Wrapper Uvx = new(
        Options("-q --quiet -v --verbose --isolated --offline --no-cache -n --refresh -U --upgrade", "--from --with --with-editable --with-requirements -p --python --index --index-url --env-file --directory --project -c"),
        Enters: ["--directory"]);

    private static readonly Wrapper OfPython = new(
        Options(
            "-q --quiet -v --verbose --isolated --offline --no-sync --frozen --locked --all-extras --dev --no-dev --no-project --active --exact --no-cache --silent -s --script -m",
            "--with --with-requirements --with-editable --extra --group --only-group --no-group -p --python --python-version --package --env-file --directory --project --index --index-url --spec --pip-args -E --env"),
        Enters: ["--directory"]);

    private static readonly Wrapper Dotenv = new(Options("-o --override --no-override -c --debug", "-e -f --file -v -p -q --quote"));

    private static readonly Wrapper Conda = new(
        Options("-v --verbose --dev --no-capture-output --live-stream --debug-wrapper-scripts", "-n --name -p --prefix --cwd"), Enters: ["--cwd"]);

    private static readonly Wrapper Bare = new(Options(""));

    private static readonly Dictionary<string, Wrapper> Wrappers = new(StringComparer.Ordinal)
    {
        ["env"] = new(Options("-i --ignore-environment -0 --null -v --debug", "-u --unset -C --chdir -S --split-string"), Sets: true, Enters: ["-C", "--chdir"]),
        ["cross-env"] = new(Options(""), Sets: true),
        ["cross-env-shell"] = new(Options(""), Sets: true),
        ["sudo"] = new(
            Options("-A -b -B -E -H -i -k -K -n -N -P -S -s --login --shell --non-interactive --preserve-env --set-home --stdin --askpass --background --no-update --bell",
                "-u --user -g --group -D --chdir -p --prompt -C --close-from -h --host -r --role -t --type -T --command-timeout -R --chroot -a --auth-type -c --login-class"),
            Sets: true, Enters: ["-D", "--chdir"], Moves: ["-i", "--login"], Shell: true),
        ["doas"] = new(Options("-n -s -L", "-u -C -a"), Shell: true),
        ["pkexec"] = new(Options("--disable-internal-agent --keep-cwd", "--user"), Moves: [""], Stays: ["--keep-cwd"]),
        ["gosu"] = new(Options(""), Before: 1),
        ["su-exec"] = new(Options(""), Before: 1),
        ["setpriv"] = new(Options(
            "--clear-groups --keep-groups --init-groups --no-new-privs --reset-env --nnp",
            "--reuid --regid --groups --ruid --euid --rgid --egid --inh-caps --ambient-caps --bounding-set --securebits --pdeathsig --selinux-label --apparmor-profile")),
        ["builtin"] = new(Options("")),
        ["command"] = new(Options("-p -v -V")),
        ["exec"] = new(Options("-c -l", "-a")),
        ["time"] = new(Options("-p -v -a -q --verbose --append --portability --quiet", "-f -o --format --output")),
        ["timeout"] = new(Options("--foreground --preserve-status --verbose -v -f -p", "-k --kill-after -s --signal"), Before: 1),
        ["gtimeout"] = new(Options("--foreground --preserve-status --verbose -v -f -p", "-k --kill-after -s --signal"), Before: 1),
        ["nice"] = new(Options("", "-n --adjustment")),
        ["ionice"] = new(Options("-t --ignore", "-c --class -n --classdata")),
        ["chrt"] = new(Options("-a -b -d -f -i -o -r -R -v --batch --deadline --fifo --idle --other --rr --reset-on-fork --verbose", "-T -P -D --sched-runtime --sched-period --sched-deadline"), Before: 1),
        ["numactl"] = new(Options("-l --localalloc -a --all", "-m --membind -N --cpunodebind -C --physcpubind -i --interleave -p --preferred")),
        ["nohup"] = new(Options("")),
        ["setsid"] = new(Options("-f --fork -c --ctty -w --wait")),
        ["stdbuf"] = new(Options("", "-i --input -o --output -e --error")),
        ["unbuffer"] = new(Options("-p")),
        ["fakeroot"] = new(Options("-u --unknown-is-real", "-l --lib --faked -s -i -b")),
        ["eatmydata"] = new(Options("")),
        ["chronic"] = new(Options("-v -e")),
        ["caffeinate"] = new(Options("-d -i -m -s -u", "-t -w")),
        ["dbus-run-session"] = new(Options("", "--config-file --dbus-daemon")),
        ["xvfb-run"] = new(Options("-a --auto-servernum -l --listen-tcp", "-e --error-file -f --auth-file -n --server-num -p --xauth-protocol -s --server-args -w --wait")),
        ["strace"] = new(Options("-f -ff -c -C -t -tt -ttt -T -v -y -yy -q -qq -i -r -z -Z", "-o -e -p -s -u -E -I -O -P -S -a -b -X")),
        ["ltrace"] = new(Options("-f -c -C -i -r -S -t -tt -ttt -T", "-o -e -p -s -u -a -n -l -x")),
        ["valgrind"] = new(Options("-v -q")),
        ["taskset"] = new(Options("-c --cpu-list -a --all-tasks"), Before: 1),
        ["prlimit"] = new(Options("--noheadings --raw --verbose", "-p --pid -o --output")),
        ["flock"] = new(
            Options("-s -x -e -n -u -o -F --shared --exclusive --nonblock --nb --unlock --close --no-fork --verbose", "-w --wait --timeout -E --conflict-exit-code -c --command"),
            Before: 1, Says: ["-c", "--command"]),
        ["systemd-run"] = new(
            Options(
                "--user --system --scope --pty --pipe --wait --collect --quiet --no-block --same-dir --remain-after-exit --send-sighup --no-ask-password --shell -t -P -G -q -d -S -r",
                "-p --property -u --unit --uid --gid -E --setenv --slice --description --working-directory --nice --service-type -H --host -M --machine --on-active --on-boot --on-startup --on-unit-active "
                    + "--on-unit-inactive --on-calendar --timer-property --path-property --socket-property --background"),
            Enters: ["--working-directory"], Moves: [""], Stays: ["--same-dir", "-d", "--scope", "--shell", "-S"], Shell: true),
        ["systemd-inhibit"] = new(Options("--list --no-pager --no-legend", "--what --who --why --mode")),
        ["runuser"] = new(Options("-l --login -m -p --preserve-environment", "-u --user -g --group -G --supp-group -c --command -s --shell -w --whitelist-environment"), Shell: true),
        ["chroot"] = new(Options("--skip-chdir", "--userspec --groups"), Before: 1, Shell: true, Away: true),
        ["nsenter"] = new(
            Options("-a --all -F --no-fork -Z --follow-context -e --env --preserve-credentials --keep-caps", "-t --target -S --setuid -G --setgid"), Shell: true, Away: true),
        ["unshare"] = new(
            Options(
                "-r --map-root-user -c --map-current-user -f --fork --keep-caps -m --mount -u --uts -i --ipc -n --net -p --pid -U --user -C --cgroup -T --time --mount-proc --kill-child",
                "-S --setuid -G --setgid -R --root -w --wd --propagation --setgroups --map-user --map-group --map-users --map-groups"),
            Enters: ["-w", "--wd"], Moves: ["-R", "--root"], Shell: true),
        ["busybox"] = new(Options("")),
        ["toybox"] = new(Options("")),
        ["sshpass"] = new(Options("-e -v -V", "-p -f -d -P")),
        ["script"] = new(
            Options("-a --append -e --return -f --flush -q --quiet -F -k -r", "-c --command -E --echo -I --log-in -O --log-out -B --log-io -T --log-timing -m --logging-format -o --output-limit -t"),
            Before: 1, Says: ["-c", "--command"]),
        ["npx"] = Npx,
        ["bunx"] = Bunx,
        ["uvx"] = Uvx,
        ["dotenv"] = Dotenv,
        ["nix-shell"] = new(Options("--pure --impure", "-p --packages -A --attr -E --expr --run --command -I --arg --argstr --keep"), Says: ["--run", "--command"], Shell: true),
    };

    // A command that runs another after a word of its own, "uv run" and "npm exec", with the options that may stand between them.
    private static readonly Dictionary<string, (string[] Words, Wrapper Behind)> Runners = new(StringComparer.Ordinal)
    {
        ["uv"] = (["run"], OfPython), ["poetry"] = (["run"], OfPython), ["pipx"] = (["run"], OfPython), ["pipenv"] = (["run"], OfPython), ["pdm"] = (["run"], OfPython), ["hatch"] = (["run"], OfPython),
        ["rye"] = (["run"], OfPython), ["npm"] = (["exec", "x"], Npx), ["pnpm"] = (["exec", "dlx"], Npx), ["yarn"] = (["exec", "dlx"], Npx), ["bun"] = (["x"], Bunx),
        ["bundle"] = (["exec"], Bare), ["mise"] = (["exec", "x"], Bare), ["asdf"] = (["exec"], Bare), ["rbenv"] = (["exec"], Bare), ["pyenv"] = (["exec"], Bare),
        ["conda"] = (["run"], Conda), ["mamba"] = (["run"], Conda), ["micromamba"] = (["run"], Conda), ["direnv"] = (["exec"], new(Options(""), Before: 1)), ["dotenv"] = (["run"], Dotenv),
        ["dotenvx"] = (["run"], new(Options("-q --quiet --overload --verbose --debug", "-f --env-file -e --env -fk --env-keys-file --convention"))),
        ["op"] = (["run"], new(Options("--no-masking --debug", "--env-file --account --environment"))),
        ["doppler"] = (["run"], new(Options("--preserve-env --no-fallback --fallback-only", "-p --project -c --config -t --token --command --mount --scope --name-transformer"), Says: ["--command"])),
        ["infisical"] = (["run"], new(Options("--watch --expand", "--env --projectId --path --token --command -c --tags"), Says: ["--command", "-c"])),
    };

    // Runners of a package by its name, which is not that of the command in it: "npx @changesets/cli@2 publish".
    private static readonly HashSet<string> OfPackages = new(StringComparer.Ordinal) { "npx", "bunx", "uvx", "npm", "pnpm", "yarn", "bun", "pipx" };

    private static readonly HashSet<string> OfScripts = new(StringComparer.Ordinal) { "uv", "poetry", "pipx", "pipenv", "pdm", "hatch", "rye", "uvx" };

    // Options a runner has in front of that word, those that name a folder among them.
    private static readonly Wrapper BeforeWord = new(
        Options("-q --quiet -v --verbose -s --silent -r --recursive -y --yes", "-C --directory --cwd --dir --prefix --filter -F -w --workspace --project --config-file --registry -f --env-file -e -n --name -p"),
        Enters: ["-C", "--directory", "--cwd", "--dir", "--prefix"]);

    // Programs whose words after "--" are no command, though nothing else is known of them here.
    private static readonly HashSet<string> NoCommand = new(StringComparer.Ordinal)
    {
        "ls", "sed", "awk", "gawk", "cut", "tr", "diff", "cmp", "stat", "file", "less", "more", "vi", "vim", "nvim", "nano", "code", "du", "df", "ps", "pkill", "pgrep", "tar", "zip", "unzip", "jq", "yq", "ack", "ag", "fzf",
        "eslint", "prettier", "stylelint", "shellcheck", "shfmt", "black", "ruff", "mypy", "flake8", "pylint", "isort", "pytest", "jest", "vitest", "mocha", "playwright", "cypress", "tsc", "webpack", "vite", "next", "astro", "ng",
        "go", "dotnet", "terraform", "tofu", "ansible-playbook", "pip", "pip3", "brew", "systemctl", "journalctl", "service", "kill", "chmod", "chown", "touch", "mkdir", "xdg-open", "open",
        "gcc", "g++", "clang", "cc", "c++", "ld", "cmake", "ctest", "ninja", "meson", "bazel", "rustc", "rustfmt", "javac", "java", "printf", "echo", "basename", "dirname", "realpath", "readlink", "md5sum", "sha256sum", "rmdir", "unlink",
    };

    /// <summary>The options one word holds, each with its value: <c>-nu root</c> is <c>-n</c> and <c>-u</c> of <c>root</c>.</summary>
    /// <param name="Taken">Those that are known, and one that is not, whose value may be the next word.</param>
    /// <param name="Known">Whether all are known.</param>
    private readonly record struct OptionsRead(List<(string Name, string? Value)> Taken, bool Known);

    // Reads the options of the word at that place, and goes on to the next word where the last of them has its value there.
    private static OptionsRead OptionsAt(List<string> args, ref int at, Dictionary<string, int> options)
    {
        var arg = args[at];
        var taken = new List<(string, string?)>();
        if (arg.StartsWith("--", StringComparison.Ordinal))
        {
            if (arg.IndexOf('=', StringComparison.Ordinal) is > 0 and var equals)
            {
                taken.Add((arg[..equals], arg[(equals + 1)..]));
                return new OptionsRead(taken, options.ContainsKey(arg[..equals]));
            }

            // A long option may be cut short, "--recurs", as long as no other begins so.
            var name = options.ContainsKey(arg) ? arg : options.Keys.Where(o => arg.Length > 3 && o.StartsWith(arg, StringComparison.Ordinal)).Take(2).ToList() is [var only] ? only : arg;
            var known = options.TryGetValue(name, out var values);
            taken.Add((name, values == 1 && at + 1 < args.Count ? args[++at] : null));
            return new OptionsRead(taken, known);
        }

        // One known as it stands, as "-ff" is.
        if (arg.Length > 2 && options.TryGetValue(arg, out var whole))
        {
            taken.Add((arg, whole == 1 && at + 1 < args.Count ? args[++at] : null));
            return new OptionsRead(taken, true);
        }

        for (var i = 1; i < arg.Length; i++)
        {
            var name = $"-{arg[i]}";
            if (!options.TryGetValue(name, out var values))
            {
                // "nice -10" and "timeout -5" give a number as the option itself.
                var number = char.IsAsciiDigit(arg[i]);
                taken.Add((number ? arg : name, null));
                return new OptionsRead(taken, number);
            }

            if (values == 1)
            {
                taken.Add((name, i + 1 < arg.Length ? arg[(i + 1)..].TrimStart('=') : at + 1 < args.Count ? args[++at] : null));
                return new OptionsRead(taken, true);
            }

            taken.Add((name, null));
        }

        return new OptionsRead(taken, true);
    }

    private static bool IsOption(string arg) => arg.Length > 1 && arg[0] == '-';

    // Goes behind the options in a row that begin there, and a "--" that ends them.
    private static int Behind(List<string> args, int at, Dictionary<string, int> options, Action<string, string?>? option = null)
    {
        for (; at < args.Count && IsOption(args[at]); at++)
        {
            if (args[at] == "--")
                return at + 1;
            foreach (var (name, value) in OptionsAt(args, ref at, options).Taken)
                option?.Invoke(name, value);
        }

        return Math.Min(at, args.Count);
    }

    // The words that are no options and no values of these. With valued, one that is not known is taken to have a value too.
    private static List<string> Operands(List<string> args, Dictionary<string, int> options, Action<string, string?>? option = null, bool valued = false)
    {
        var operands = new List<string>();
        for (var at = 0; at < args.Count; at++)
        {
            if (args[at] == "--")
            {
                operands.AddRange(args[(at + 1)..]);
                break;
            }

            if (!IsOption(args[at]))
            {
                operands.Add(args[at]);
                continue;
            }

            var read = OptionsAt(args, ref at, options);
            foreach (var (name, value) in read.Taken)
                option?.Invoke(name, value);
            if (valued && !read.Known && read.Taken[^1].Value is null && at + 1 < args.Count && !IsOption(args[at + 1]))
                at++;
        }

        return operands;
    }

    // The command given to another. An option it does not know is read both ways, with a value and without one, and may change the
    // folder too.
    private string Through(string name, Wrapper wrapper, List<string> args, int from, Scope scope, string? input, int unknown = 0)
    {
        Spend(1 + (args.Count / CopiedAStep));
        var inside = scope;
        Scope Own() => inside = ReferenceEquals(inside, scope) ? CopyOf(scope) : inside;
        var moves = wrapper.Moves is [""];
        var at = from;
        for (; at < args.Count; at++)
        {
            var arg = args[at];
            if (arg == "--")
            {
                at++;
                break;
            }

            if (name == "env" && arg == "-")
                continue;
            if (!IsOption(arg))
                break;
            var read = OptionsAt(args, ref at, wrapper.Options);
            foreach (var (option, value) in read.Taken)
            {
                // The rest of the words belongs to the command that is given as text.
                if (name == "env" && option is "-S" or "--split-string")
                    return Script(Joined(' ', [value ?? "", .. args[Math.Min(at + 1, args.Count)..]]), inside, input);
                if (wrapper.Says?.Contains(option) == true)
                    return Script(value ?? "", inside, input);
                var folder = wrapper.Enters?.Contains(option) == true ? value
                    : name == "systemd-run" && option is "-p" or "--property" && value?.StartsWith("WorkingDirectory=", StringComparison.Ordinal) == true ? value["WorkingDirectory=".Length..]
                    : null;
                if (folder is not null)
                {
                    Enter(Own(), folder);
                    moves = false;
                }

                if (wrapper.Moves?.Contains(option) == true)
                    (Own().Directory, inside.Unplaced) = (Unknown, true);
                if (wrapper.Stays?.Contains(option) == true)
                    moves = false;
            }

            if (read.Known)
                continue;
            Own().Unplaced = true;
            if (arg.Contains('=', StringComparison.Ordinal) || at + 1 >= args.Count || IsOption(args[at + 1]))
                continue;
            if (++unknown > MostUnknownOptions)
            {
                Unclear();
                return Unknown;
            }

            Through(name, wrapper, args, at + 2, CopyOf(inside), input, unknown);
        }

        if (moves)
            Own().Unplaced = true;
        if (wrapper.Away)
            Own().Away = true;

        var set = new List<(string Name, string? Value)>();
        if (wrapper.Sets)
        {
            for (; at < args.Count; at++)
            {
                var equals = args[at].IndexOf('=', StringComparison.Ordinal);
                // "env $(cat .env) command": what a file or a program says in front of the command are variables, whichever they are.
                if (name == "env" && equals < 0 && at + 1 < args.Count && args[at].Length > 0 && args[at].All(c => BashMarks.Unsure(c.ToString())))
                {
                    Own().Sourced = true;
                    continue;
                }

                if (equals <= 0)
                    break;
                var variable = args[at][..equals];
                set.Add((variable, inside.Variables.GetValueOrDefault(variable)));
                inside.Variables[variable] = args[at][(equals + 1)..];
            }
        }

        // "command" passes over a function of that name.
        if (name is "command" or "builtin" && at < args.Count && inside.Functions.ContainsKey(args[at]))
            Own().Functions.Remove(args[at]);

        at += wrapper.Before;
        var printed = wrapper.Before > 0 && at + 1 < args.Count && wrapper.Says?.Contains(args[at]) == true ? Script(args[at + 1], inside, input)
            : at < args.Count ? Given(name, args[at..], inside, input)
            : wrapper.Shell && input is not null ? Given(input, inside)
            : name is "nohup" or "exec" ? "" : OfMachine;
        foreach (var (variable, value) in set)
        {
            if (value is null)
                inside.Variables.Remove(variable);
            else
                inside.Variables[variable] = value;
        }

        return printed;
    }

    // The command a wrapper was given, whose first word may be the name of a package or a script of Python's instead.
    private string Given(string by, List<string> words, Scope scope, string? input)
    {
        if (OfScripts.Contains(by) && (words[0] == "-" || IsAddress(words[0]) || words[0].EndsWith(".py", StringComparison.Ordinal)))
            return Language("python", words, scope, input);
        return Run(OfPackages.Contains(by) && !IsAddress(words[0]) ? [CommandOf(words[0]), .. words[1..]] : words, scope, input);
    }

    // The command a package is run by: without its version, and for one named "cli" what the package is of.
    private static string CommandOf(string package)
    {
        if (package.IndexOfAny(['@', '='], Math.Min(1, package.Length)) is > 0 and var version)
            package = package[..version];
        return package.StartsWith('@') && package.EndsWith("/cli", StringComparison.Ordinal) ? package[1..^"/cli".Length] : package;
    }

    // Goes to a folder by a name of it. From a folder that is not certain, only one named whole is.
    private static void Enter(Scope scope, string to)
    {
        scope.Unplaced &= !to.StartsWith('/') || BashMarks.Unsure(to);
        scope.Directory = Resolved(to, scope);
    }

    // "uv run command": what a runner is given behind its own word; null where that word does not stand there.
    private string? RunBy(string name, List<string> args, Scope scope, string? input)
    {
        if (name == "corepack")
            return args.Count > 1 ? Run(args, scope, input) : null;
        if (name == "uv" && args is ["tool", "run", _, ..])
            return Through("uvx", Uvx, args, 2, scope, input);
        if (!Runners.TryGetValue(name, out var runner))
            return null;
        var inside = scope;
        for (var at = 0; at + 1 < args.Count; at++)
        {
            if (runner.Words.Contains(args[at]))
                return Through(name, runner.Behind, args, at + 1, inside, input);
            if (!IsOption(args[at]))
                return null;
            var read = OptionsAt(args, ref at, BeforeWord.Options);
            inside = CopyOf(inside);
            foreach (var (option, value) in read.Taken)
            {
                if (BeforeWord.Enters!.Contains(option) && value is not null)
                    Enter(inside, value);
                // Run in a package of the project's, whose folder is not said.
                inside.Unplaced |= option is "--filter" or "-F" or "-r" or "--recursive" or "-w" or "--workspace";
            }

            // An option that is not known may change the folder too, and have the next word as its value.
            inside.Unplaced |= !read.Known;
            if (!read.Known && at + 1 < args.Count && !IsOption(args[at + 1]) && !runner.Words.Contains(args[at + 1]))
                at++;
        }

        return null;
    }

    // ---- scripts ------------------------------------------------------------------------------

    private string Shell(string name, List<string> args, Scope scope, string? input)
    {
        var (asText, fromInput, strict) = (false, false, false);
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
                // fish gives a script so.
                asText |= option == "--command";
                continue;
            }

            // Read and not run.
            if (option[0] == '-' && option.Contains('n', StringComparison.Ordinal))
                return "";
            strict |= option[0] == '-' && option.Contains('e', StringComparison.Ordinal);
            asText |= option[0] == '-' && option.Contains('c', StringComparison.Ordinal);
            fromInput |= option.Contains('s', StringComparison.Ordinal);
            if (option[^1] is 'o' or 'O')
                at++;
        }

        if (at < args.Count && args[at] == "-" && !asText)
            at++;
        var inside = CopyOf(scope).Apart();
        (inside.Itself, inside.Strict) = (name, strict);
        if (asText)
        {
            if (at >= args.Count)
                return "";
            if (at + 1 < args.Count)
                inside.Itself = args[at + 1];
            inside.Arguments = at + 2 <= args.Count ? args[Math.Min(at + 2, args.Count)..] : [];
            return Script(args[at], inside, input);
        }

        if (at >= args.Count || fromInput)
            return input is null ? "" : Given(input, inside);
        inside.Itself = args[at];
        inside.Arguments = args[(at + 1)..];
        return RunFile(args[at], args[(at + 1)..], inside, input);
    }

    // A script that comes in as a command's input. One that a file holds, or a program prints, passes by as a file itself would.
    private string Given(string input, Scope scope) => IsOfMachine(input) ? OfMachine : Script(input, scope, null);

    // Whether all of a text is what files and programs of this machine give.
    private static bool IsOfMachine(string text) =>
        text.Contains(BashMarks.OfMachine, StringComparison.Ordinal) && text.All(c => c == BashMarks.OfMachine || char.IsWhiteSpace(c));

    private string Source(List<string> args, Scope scope, string? input)
    {
        var content = ContentOf(args[0], scope, input);
        if (args[0].Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload();
        else if (content.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload(args[0], scope);
        else if (!IsOfMachine(content))
            Returned(scope, () => Script(content, scope, null));
        else
            RunsScript(args[0], scope, loaded: true);
        scope.Sourced = true;
        return "";
    }

    private static readonly Dictionary<string, int> SwitchOptions = Options(
        "-l --login -m -p --preserve-environment -f --fast -P --pty -T --no-pty", "-c --command --session-command -g --group -G --supp-group -s --shell -w --whitelist-environment");

    // "su - bob -c command": an account's login starts in its own home.
    private string SwitchUser(List<string> args, Scope scope, string? input)
    {
        var inside = CopyOf(scope);
        string? script = null;
        var login = false;
        var user = "";
        void Take(string option, string? value)
        {
            login |= option is "-l" or "--login";
            if (option is "-c" or "--command" or "--session-command")
                script = value ?? "";
        }

        // What stands behind "--" is the shell's own: "su bob -- -c command".
        foreach (var word in Operands([.. args.Where(a => a != "--")], SwitchOptions, Take))
        {
            if (word == "-")
                login = true;
            else if (user.Length == 0)
                user = word;
        }

        inside.Variables["HOME"] = HomeOf(user);
        if (login)
            (inside.Directory, inside.Unplaced) = (HomeOf(user), true);
        return script is not null ? Script(script, inside, input) : input is null ? "" : Given(input, inside);
    }

    private static readonly Dictionary<string, int> SshOptions = Options(
        "-4 -6 -A -a -C -f -G -g -K -k -M -N -n -q -s -T -t -V -v -X -x -Y -y", "-B -b -c -D -E -e -F -I -i -J -L -l -m -O -o -P -p -Q -R -S -W -w");

    // Another machine, of which only what the command says is known. What it prints comes from there, as a download does.
    private string Remote(List<string> args, Scope scope, string? input)
    {
        // Options may stand on both sides of the machine's name, and "--" before the command.
        var at = Behind(args, Behind(args, 0, SshOptions) + 1, SshOptions);
        var there = new Scope { Directory = _place.Home, Sourced = true, Away = true };
        var printed = at < args.Count ? Script(Joined(' ', args[at..]), there, input) : input is null ? "" : Given(input, there);
        return BashMarks.Unsure(printed) ? Fetched : printed;
    }

    private static readonly Dictionary<string, int> EachOptions = Options(
        "-0 --null -r --no-run-if-empty -t --verbose -p --interactive -x --exit -o --open-tty -i --replace -l -e --eof",
        "-a --arg-file -d --delimiter -E -I -L -n -P -s --max-args --max-procs --max-lines --max-chars --process-slot-var");

    private static readonly Dictionary<string, int> ParallelOptions = Options(
        "-0 --null -r --no-run-if-empty -t --verbose -p --interactive -x --xargs -k --keep-order --bar --progress --eta -X -m -u --ungroup --line-buffer --lb -q --quote --dry-run --pipe --plus --tag --will-cite --gnu --link",
        "-a --arg-file -d --delimiter -E -I -L -n -N -P -s -S --sshlogin --max-args --max-procs -j --jobs --max-chars -C --colsep --wd --workdir --timeout --joblog --results --retries --delay --load --memfree --halt --tmpdir --shuf --env --block --recstart --recend");

    // The command run for what comes in: "xargs", and "parallel", whose command is a script and whose items may stand after ":::".
    private string Each(string name, List<string> args, Scope scope, string? input, int unknown = 0)
    {
        var parallel = name == "parallel";
        var inside = CopyOf(scope);
        var replaced = parallel ? "{}" : null;
        var at = 0;
        for (; at < args.Count && IsOption(args[at]) && args[at] != "--"; at++)
        {
            var read = OptionsAt(args, ref at, parallel ? ParallelOptions : EachOptions);
            foreach (var (option, value) in read.Taken)
            {
                if (option is "-I" && value is not null)
                    replaced = value;
                else if (option is "-i" or "--replace" && !parallel)
                    replaced = value ?? "{}";
                else if (option is "-a" or "--arg-file")
                    input = OfMachine;
                else if (option is "--wd" or "--workdir" && value is not null)
                    Enter(inside, value);
                else if (option is "--dry-run" or "--dryrun" && parallel)
                    return Unknown;
                else if (option is "-S" or "--sshlogin")
                    inside.Away = true;
            }

            if (read.Known)
                continue;
            if (++unknown > MostUnknownOptions)
            {
                Unclear();
                return Unknown;
            }

            // Read with a value too.
            if (at + 1 < args.Count && !IsOption(args[at + 1]))
                Each(name, args[(at + 2)..], CopyOf(inside), input, unknown);
        }

        if (at < args.Count && args[at] == "--")
            at++;
        var command = args[Math.Min(at, args.Count)..];
        if (parallel && command.FindIndex(c => c is ":::" or ":::+" or "::::") is >= 0 and var stands)
        {
            input = command[stands] == "::::" ? OfMachine : Joined('\n', command[(stands + 1)..].Where(c => c is not (":::" or ":::+")));
            command = command[..stands];
        }

        var items = input is null ? [Unknown] : Lines(input).SelectMany(l => replaced is null ? l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries) : [l]).Distinct(StringComparer.Ordinal).ToList();
        if (items.Count > MostTurns)
            items = [Unknown];
        if (command.Count == 0)
            return input is null ? "" : parallel ? Given(input, inside) : input;
        if (parallel)
        {
            var script = BashMarks.Written(Joined(' ', command));
            var text = "";
            foreach (var item in items)
                text = Both(text, Script(Placed(script, item), CopyOf(inside), null));
            return text;
        }

        if (replaced is null || !command.Any(c => c.Contains(replaced, StringComparison.Ordinal)))
            return Run([.. command, .. items], CopyOf(inside), null);
        var printed = "";
        foreach (var item in items)
            printed = Both(printed, Run([.. command.Select(c => Put(c, replaced, item))], CopyOf(inside), null));
        return printed;
    }

    // An item of "parallel" in its places in the script, "{/}" being its file's name alone; at the end where the script has none.
    private string Placed(string script, string item)
    {
        var slash = item.LastIndexOf('/');
        var file = item[(slash + 1)..];
        static string Stem(string name) => name.LastIndexOf('.') is > 0 and var dot && dot > name.LastIndexOf('/') ? name[..dot] : name;
        var placed = script;
        foreach (var (place, part) in new[] { ("{}", item), ("{1}", item), ("{.}", Stem(item)), ("{/}", file), ("{/.}", Stem(file)), ("{//}", slash < 0 ? "." : item[..slash]) })
            placed = Put(placed, place, part);
        return placed == script ? Made($"{script} {item}") : placed;
    }

    private static readonly Dictionary<string, int> TmuxOptions = Options(
        "-2 -8 -C -D -d -P -A -E -X -k -a -b -h -v -f -l -R -H -K -M -N -Z -u", "-s -t -c -n -x -y -e -F -L -S -p");

    // "tmux new-session -d 'command'", and keys sent to a pane that is somewhere else.
    private string Tmux(List<string> args, Scope scope, string? input)
    {
        // Several commands stand in a row, each ended by a ";" of tmux's own.
        for (var from = 0; from < args.Count;)
        {
            var end = args.FindIndex(from, a => a is ";" or "\\;") is >= 0 and var found ? found : args.Count;
            var inside = CopyOf(scope);
            var words = args[from..end];
            from = end + 1;
            var at = Behind(words, 0, TmuxOptions);
            if (at + 1 >= words.Count)
                continue;
            var command = words[at];
            words = words[Behind(words, at + 1, TmuxOptions, (option, value) =>
            {
                if (option == "-c" && value is not null)
                    Enter(inside, value);
            })..];
            if (command is "new-session" or "new" or "new-window" or "neww" or "split-window" or "splitw" or "respawn-pane" or "respawn-window" or "run-shell" or "run" or "display-popup" or "popup")
            {
                Script(Joined(' ', words), inside, input);
            }
            else if (command is "send-keys" or "send")
            {
                inside.Unplaced = true;
                Script(Joined(' ', words.Select(w => w is "Enter" or "C-m" or "KPEnter" ? "\n" : w)), inside, input);
            }
        }

        return "";
    }

    private static readonly Dictionary<string, int> ScreenOptions = Options("-a -A -d -D -i -l -m -O -q -r -R -U -v -x -X -f -L", "-S -c -e -h -p -s -t -T -Logfile");

    private string Screen(List<string> args, Scope scope, string? input)
    {
        var words = args[Behind(args, 0, ScreenOptions)..];
        if (words is ["stuff", var keys, ..])
        {
            var inside = CopyOf(scope);
            inside.Unplaced = true;
            return Script(BashParser.Unescaped(keys), inside, input);
        }

        return words.Count == 0 ? "" : Run(words, CopyOf(scope), input);
    }
}
