using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    // What the command itself put in a file: what it downloaded or wrote, and what a substituted process prints. A download whose name
    // is not known, or that is one of several, is kept as the pattern of its path.
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    // The downloads this command made, and those it ran: one that ran is no fresh download any more, until it is made again.
    private readonly HashSet<string> _made = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ran = new(StringComparer.Ordinal);
    private int _opened;

    private static readonly HashSet<string> Fetchers = new(StringComparer.Ordinal) { "curl", "wget", "wget2", "aria2c", "http", "https", "xh", "xhs", "fetch" };

    // Stands for everything in a folder, however deep.
    private static readonly string Deep = $"{BashMarks.Star}{BashMarks.Star}/{BashMarks.Star}";

    private void RunsDownload() => Found(AlwaysAskRules.Download, "Run what it downloads");

    private void RunsDownload(string file, Scope scope)
    {
        RunsDownload();
        _ran.UnionWith(DownloadsAt(Resolved(file, scope)));
    }

    // The downloads the command leaves behind and did not run.
    private List<string> Left() => [.. _files.Where(f => f.Value == Fetched && _made.Contains(f.Key) && !_ran.Contains(f.Key) && !BashMarks.Unsure(f.Key)).Select(f => f.Key)];

    private static bool IsAddress(string word) =>
        word.IndexOf("://", StringComparison.Ordinal) is > 0 and var scheme && word.AsSpan(0, scheme).IndexOfAnyExcept(AddressCharacters) < 0;

    private static readonly System.Buffers.SearchValues<char> AddressCharacters = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789+.-");

    // ---- files --------------------------------------------------------------------------------

    private void Keep(string file, string text, Scope scope, bool adds = false)
    {
        var path = Resolved(file, scope);
        if (path.StartsWith("/dev/", StringComparison.Ordinal))
            return;
        if (adds)
            text = Both(_files.GetValueOrDefault(path, OfMachine + "\n"), text);
        if (text.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            Downloads(path);
        else if (BashMarks.Unsure(path))
            _files.Remove(path);
        else
            _files[path] = text;
    }

    private void Downloads(string path)
    {
        _files[path] = Fetched;
        _made.Add(path);
        _ran.Remove(path);
    }

    private string ContentOf(string file, Scope scope, string? input)
    {
        if (file is "-" or "/dev/stdin" or "/dev/fd/0")
            return input ?? "";
        var path = Resolved(file, scope);
        return _files.TryGetValue(path, out var held) ? held : DownloadsAt(path).Any() ? Fetched : OfMachine;
    }

    // The downloads a path may be: the file of that name, those a pattern in either may meet, those in a folder that is one.
    private List<string> DownloadsAt(string path)
    {
        if (BashMarks.Unsure(path))
            return [];
        var parts = Parts(path);
        return [.. _files.Where(f => f.Value == Fetched && !BashMarks.Unsure(f.Key) && (f.Key == path || ((IsPattern(path) || IsPattern(f.Key)) && MayMeet(parts, Parts(f.Key))))).Select(f => f.Key)];
    }

    // Whether a file may be a download without its being known: where it lies is not, or how a download in its folder is named.
    private bool MayBeDownload(string file, Scope scope)
    {
        var name = file[(file.LastIndexOf('/') + 1)..];
        if (BashMarks.Unsure(file))
            return _files.Any(f => f.Value == Fetched && (BashMarks.Unsure(name) || f.Key.EndsWith("/" + name, StringComparison.Ordinal)));
        var path = Resolved(file, scope);
        return _files.Any(f => f.Value == Fetched && BashMarks.Unsure(f.Key) && f.Key[..(f.Key.LastIndexOf('/') + 1)] == path[..(path.LastIndexOf('/') + 1)]);
    }

    private void RunsIfDownload(string file, Scope scope)
    {
        if (ContentOf(file, scope, null).Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload(file, scope);
        else if (MayBeDownload(file, scope))
            Unclear();
    }

    // A command by its bare name is a file of a folder in PATH, and none of the folder it is called in.
    private void RunsIfOnPath(string name, Scope scope)
    {
        var folders = Lookup("PATH", scope);
        var ran = _files.Where(f => f.Value == Fetched && f.Key.EndsWith("/" + name, StringComparison.Ordinal) && f.Key[..^(name.Length + 1)] is var folder
            && (folder.EndsWith("bin", StringComparison.Ordinal) || BashMarks.Unsure(folders) || folders.Split(':').Contains(folder))).Select(f => f.Key).ToList();
        if (ran.Count == 0)
            return;
        RunsDownload();
        _ran.UnionWith(ran);
    }

    private static readonly Dictionary<string, int> MoveOptions = Options(
        "-a -b -c -C -d -D -f -F -H -i -l -L -n -p -P -r -R -s -T -u -v -x -Z --archive --force --interactive --link --no-clobber --no-target-directory --parents --recursive --symbolic --symbolic-link --relative --update --verbose",
        "-t --target-directory -S --suffix -m --mode -o --owner -g --group");

    // A download moved, copied or linked is the download still, and so is what is in a folder that is.
    private void Moved(string name, List<string> args, Scope scope)
    {
        string? into = null;
        var paths = Operands(args, MoveOptions, (option, value) =>
        {
            if (option is "-t" or "--target-directory")
                into = value;
        });
        if (into is null && paths.Count == 1 && name == "ln")
            into = ".";
        if (into is null && paths.Count < 2)
            return;
        var folder = into is not null || paths.Count > 2 || paths[^1].EndsWith('/') || paths[^1] is "." or "..";
        into ??= paths[^1];
        if (paths.Count > 1 && paths[^1] == into)
            paths.RemoveAt(paths.Count - 1);
        foreach (var from in paths)
        {
            var source = Resolved(from, scope);
            var there = Resolved($"{into}/{source[(source.LastIndexOf('/') + 1)..]}", scope);
            // What the target held is gone; what this command wrote to the source is in it now.
            foreach (var target in new[] { there, Resolved(into, scope) }.Where(t => _files.GetValueOrDefault(t) is { } held && held != Fetched))
                _files.Remove(target);
            if (_files.TryGetValue(source, out var text) && text != Fetched)
                (_files[there], _files[Resolved(into, scope)]) = (text, text);
            foreach (var file in DownloadsAt(source))
            {
                // Under its own name, and where the target may be a file, under that.
                Downloads(IsPattern(source) ? Resolved($"{into}/{file[(file.LastIndexOf('/') + 1)..]}", scope) : there);
                if (!folder)
                    Downloads(Resolved(into, scope));
            }

            foreach (var file in _files.Where(f => f.Value == Fetched && f.Key.StartsWith(source + "/", StringComparison.Ordinal)).Select(f => f.Key[source.Length..]).ToList())
            {
                Downloads(there + file);
                Downloads(Resolved(into, scope) + file);
            }
        }
    }

    // "gunzip i.sh.gz" leaves i.sh.
    private void Unpacked(List<string> args, Scope scope)
    {
        foreach (var file in args.Where(a => !IsOption(a) && a.LastIndexOf('.') > a.LastIndexOf('/') + 1 && DownloadsAt(Resolved(a, scope)).Count > 0).ToList())
            Downloads(Resolved(file[..file.LastIndexOf('.')], scope));
    }

    // Whether what a command prints is made of something from the network: what it was given, or a file it names.
    private bool Carries(List<string> args, Scope scope, string? input) =>
        input?.Contains(BashMarks.Fetched, StringComparison.Ordinal) == true
        || args.Any(a => a.Contains(BashMarks.Fetched, StringComparison.Ordinal) || (!BashMarks.Unsure(a) && _files.GetValueOrDefault(Resolved(a, scope)) == Fetched));

    // ---- programs that download ---------------------------------------------------------------

    private static readonly Dictionary<string, int> CurlOptions = Options(
        "-# -0 -1 -2 -3 -4 -6 -a -B -f -g -G -i -I -j -J -k -l -L -M -n -N -O -p -q -R -s -S -v -V -Z --remote-name --remote-name-all --remote-header-name --remote-time --create-dirs --fail --fail-with-body --fail-early "
            + "--silent --show-error --location --location-trusted --insecure --compressed --include --head --verbose --progress-bar --no-progress-meter --http1.1 --http2 --http3 --ipv4 --ipv6 --globoff --get --netrc --parallel "
            + "--no-buffer --no-clobber --retry-all-errors --retry-connrefused --ssl-reqd --tlsv1.2 --tlsv1.3 --tcp-nodelay --anyauth --basic --digest --ntlm --negotiate --append --path-as-is --junk-session-cookies --raw --styled-output",
        "-A -b -c -C -d -D -e -E -F -H -K -m -o -P -Q -r -t -T -u -U -w -x -X -y -Y -z --output --output-dir --url --request --header --data --data-raw --data-binary --data-ascii --data-urlencode --json --form --form-string --user "
            + "--user-agent --referer --cookie --cookie-jar --proxy --proxy-user --cacert --capath --cert --cert-type --key --key-type --pass --max-time --connect-timeout --retry --retry-delay --retry-max-time --write-out --resolve "
            + "--connect-to --interface --limit-rate --max-filesize --max-redirs --range --continue-at --upload-file --dump-header --trace --trace-ascii --stderr --config --unix-socket --oauth2-bearer --aws-sigv4 --time-cond --etag-save "
            + "--etag-compare --ciphers --dns-servers --doh-url --local-port --noproxy --parallel-max --rate --socks5 --socks5-hostname --speed-limit --speed-time --variable --expand-url --expand-output --expand-data --expand-header");

    private static readonly Dictionary<string, int> WgetOptions = Options(
        "-b -c -d -E -F -h -H -k -K -L -m -n -N -nc -nd -nH -np -nv -p -q -r -S -v -V -x -4 -6 --quiet --verbose --no-verbose --continue --timestamping --no-clobber --recursive --mirror --page-requisites --no-parent --no-directories "
            + "--force-directories --no-host-directories --content-disposition --trust-server-names --no-check-certificate --show-progress --server-response --spider --background --convert-links --adjust-extension --https-only --no-proxy "
            + "--no-cache --no-cookies --inet4-only --inet6-only --retry-connrefused --compression --progress",
        "-a -A -B -D -e -i -I -l -o -O -P -Q -R -t -T -U -w -X --output-document --directory-prefix --output-file --append-output --input-file --tries --timeout --connect-timeout --read-timeout --wait --waitretry --user --password "
            + "--user-agent --header --post-data --post-file --body-data --body-file --method --referer --limit-rate --quota --level --accept --reject --accept-regex --reject-regex --domains --ca-certificate --certificate --private-key "
            + "--load-cookies --save-cookies --cut-dirs --default-page --base --bind-address --execute --http-user --http-password --proxy-user --proxy-password");

    private static readonly Dictionary<string, int> AriaOptions = Options("-c -q -V -D -Z", "-o --out -d --dir -x -s -j -k -i -l -m -t -S -T -M --max-connection-per-server --split --header --checksum --user-agent --referer");

    private static readonly Dictionary<string, int> HttpOptions = Options("-b -h -v -d -f -j -c -F -q -4 -6 -m --body --headers --verbose --download --form --json --continue --follow --quiet --ignore-stdin --check-status -I --offline", "-o --output -a --auth -A --auth-type -s --style -p --print --session --timeout --verify --proxy --pretty");

    // What it prints is from the network, and so is the file it writes instead.
    private string Fetch(string name, List<string> args, Scope scope)
    {
        var files = new List<string>();
        var (named, unnamed, tree) = (name is "wget" or "wget2" or "aria2c", false, false);
        var printed = !named;
        var folder = "";
        var addresses = new List<string>();
        var options = name switch { "curl" => CurlOptions, "wget" or "wget2" => WgetOptions, "aria2c" => AriaOptions, _ => HttpOptions };
        addresses.AddRange(Operands(args, options, (option, value) =>
        {
            switch (name, option)
            {
                case ("wget" or "wget2", "-O" or "--output-document"):
                    files.Add(value ?? "");
                    named = false;
                    break;
                case ("wget" or "wget2", "-P" or "--directory-prefix"):
                case ("aria2c", "-d" or "--dir"):
                case ("curl", "--output-dir"):
                    folder = (value ?? "").TrimEnd('/') + "/";
                    break;
                case ("wget" or "wget2", "--content-disposition" or "--trust-server-names" or "-i" or "--input-file"):
                case ("curl", "-J" or "--remote-header-name"):
                    unnamed = true;
                    break;
                case ("wget" or "wget2", "-r" or "--recursive" or "-m" or "--mirror" or "-x" or "--force-directories" or "-p" or "--page-requisites"):
                    tree = true;
                    break;
                case ("curl", "-O" or "--remote-name" or "--remote-name-all"):
                    (named, printed) = (true, false);
                    break;
                case ("curl", "--url" or "--expand-url") when value is not null:
                    addresses.Add(value);
                    break;
                case ("wget" or "wget2" or "aria2c", "-o" or "--output-file"):
                    if (name == "aria2c")
                        files.Add(value ?? "");
                    break;
                case ("http" or "https" or "xh" or "xhs", "-d" or "--download"):
                    (named, printed) = (true, false);
                    break;
                case (_, "-o" or "--output" or "--out"):
                    files.Add(value ?? "");
                    printed = false;
                    break;
            }
        }));

        if (named)
        {
            foreach (var address in addresses.Where(a => a.Contains('/', StringComparison.Ordinal) || a.Contains('.', StringComparison.Ordinal) || BashMarks.Unsure(a)))
            {
                // The file has the last part of the address as its name, for wget with what is asked behind it.
                var path = address.Split('?', '#')[0].TrimEnd('/');
                files.Add(path.Contains('/', StringComparison.Ordinal) ? path[(path.LastIndexOf('/') + 1)..] : Unknown);
                if (address.Contains('?', StringComparison.Ordinal))
                    files.Add(address[(address[..address.IndexOf('?', StringComparison.Ordinal)].LastIndexOf('/') + 1)..]);
                if (tree && IsAddress(address))
                    files.Add($"{new string([.. address[(address.IndexOf("://", StringComparison.Ordinal) + 3)..].TakeWhile(c => c != '/')])}/{Deep}");
            }

            if (unnamed)
                files.Add(Unknown);
        }

        foreach (var file in files.Where(f => f is not ("" or "-" or "/dev/stdout")))
            Keep(file.StartsWith('/') ? file : $"{(folder.Length == 0 ? "./" : folder)}{file}", Fetched, scope);
        return printed || files.Any(f => f is "-" or "/dev/stdout") ? Fetched : "";
    }

    private static readonly Dictionary<string, int> ScpOptions = Options("-3 -4 -6 -A -B -C -O -p -q -r -R -s -T -v", "-c -D -F -i -J -l -o -P -S -X");

    private static readonly Dictionary<string, int> RsyncOptions = Options(
        "-0 -4 -6 -a -A -b -c -C -d -D -E -F -g -h -H -i -I -J -k -K -l -L -m -n -N -o -O -p -P -q -r -R -s -S -t -u -U -v -W -x -X -y -z --archive --compress --recursive --verbose --progress --delete --delete-before --delete-after "
            + "--delete-during --delete-excluded --partial --update --dry-run --links --perms --times --human-readable --stats --checksum --relative --quiet --inplace --prune-empty-dirs --ignore-existing --existing",
        "-B -e -f -M -T --rsh --exclude --include --exclude-from --include-from --filter --files-from --port --chmod --chown --bwlimit --log-file --backup-dir --suffix --link-dest --compare-dest --copy-dest --rsync-path "
            + "--password-file --out-format --timeout --contimeout --max-size --min-size --temp-dir --partial-dir --info --debug --remote-option");

    // What comes from another machine is a download as well. "rsync --delete" makes a folder like another: what only it had is gone.
    private void Copied(string name, List<string> args, Scope scope)
    {
        var (whole, deletes, rehearsed) = (false, false, false);
        var paths = Operands(args, name == "scp" ? ScpOptions : RsyncOptions, (option, _) =>
        {
            whole |= option is "-r" or "-a" or "--archive" or "--recursive";
            deletes |= name == "rsync" && option.StartsWith("--del", StringComparison.Ordinal);
            rehearsed |= name == "rsync" && option is "-n" or "--dry-run";
        });
        if (paths.Count < 2 || rehearsed || Elsewhere(paths[^1]))
            return;
        if (deletes)
            Deletes(paths[^1], scope, deep: true);
        Brought(paths, whole, scope);
    }

    private static bool Elsewhere(string path) =>
        IsAddress(path) || (path.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon && !path[..colon].Contains('/', StringComparison.Ordinal));

    private void Brought(List<string> paths, bool whole, Scope scope)
    {
        var into = paths[^1];
        foreach (var from in paths[..^1].Where(Elsewhere))
        {
            var file = from[(from.IndexOf(':', StringComparison.Ordinal) + 1)..];
            var here = Pattern(file[(file.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/'));
            Downloads(Resolved($"{into}/{here}", scope));
            if (!(into.EndsWith('/') || into is "." or ".."))
                Downloads(Resolved(into, scope));
            if (whole)
            {
                Downloads(Resolved($"{into}/{here}/{Deep}", scope));
                if (file.EndsWith('/') || !into.EndsWith('/'))
                    Downloads(Resolved($"{into}/{Deep}", scope));
            }
        }
    }

    private static readonly Dictionary<string, int> StoreOptions = Options(
        "-m -q -r -R -n -v -P --recursive --quiet --no-progress --only-show-errors --dryrun --dry-run --progress --verbose --delete", "--profile --region --endpoint-url --exclude --include --config --project --account --acl --transfers -h -o");

    // The programs of online stores, which copy as "cp" does with an address for one side: "aws s3 cp s3://x/i.sh .".
    private string Stored(List<string> args, Scope scope)
    {
        var words = Operands(args, StoreOptions);
        var act = words.FindIndex(w => w is "cp" or "copy" or "copyto" or "sync" or "mv" or "move" or "rsync" or "get" or "cat");
        if (act < 0)
            return OfMachine;
        var paths = words[(act + 1)..];
        if (paths.Any(Elsewhere) && (words[act] == "cat" || paths[^1] == "-"))
            return Fetched;
        if (paths.Count > 1 && !Elsewhere(paths[^1]))
            Brought(paths, whole: words[act] is not "cp" || args.Any(a => a is "-r" or "-R" or "--recursive"), scope);
        return OfMachine;
    }

    // ---- package managers ---------------------------------------------------------------------

    /// <summary>A package manager that installs a package's file as well, whose scripts it then runs, mostly as root.</summary>
    /// <param name="Words">The words that have it install what stands behind them, a package of its repositories or a file.</param>
    /// <param name="Letters">Where an option has it install files, the letters of those.</param>
    /// <param name="Options">Those options by their long names.</param>
    /// <param name="NotLetters">The letters of the options with which it only asks, checks or fetches.</param>
    /// <param name="Not">Those options by their long names.</param>
    private sealed record Installer(string[] Words, string Letters, string[] Options, string NotLetters, string[] Not);

    private static readonly Installer Apt = new(["install", "reinstall"], "", [], "sd", ["--simulate", "--just-print", "--dry-run", "--recon", "--no-act", "--download-only"]);

    private static readonly Installer Dnf = new(["install", "localinstall", "reinstall", "upgrade", "update", "downgrade"], "", [], "", ["--assumeno", "--downloadonly"]);

    private static readonly Installer Pacman = new([], "U", ["--upgrade"], "pw", ["--print", "--downloadonly"]);

    private static readonly Dictionary<string, Installer> Installers = new(StringComparer.Ordinal)
    {
        ["dpkg"] = new([], "i", ["--install", "--unpack"], "", ["--dry-run", "--no-act", "--simulate"]),
        ["rpm"] = new([], "iUF", ["--install", "--upgrade", "--freshen", "--reinstall"], "qVKe", ["--query", "--verify", "--checksig", "--erase", "--test"]),
        ["apt"] = Apt, ["apt-get"] = Apt, ["nala"] = Apt,
        ["dnf"] = Dnf, ["dnf5"] = Dnf, ["microdnf"] = Dnf, ["yum"] = Dnf,
        ["zypper"] = new(["install", "in"], "", [], "Dd", ["--dry-run", "--download-only"]),
        ["pacman"] = Pacman, ["yay"] = Pacman, ["paru"] = Pacman,
        ["installer"] = new(["-pkg", "-package"], "", [], "", []),
    };

    private void Installs(Installer installer, List<string> args, Scope scope, string? input)
    {
        bool Has(string letters, string[] names) =>
            args.Any(a => names.Contains(a) || (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.AsSpan(1).IndexOfAny(letters) >= 0));
        var from = installer.Words.Length > 0 ? args.FindIndex(a => installer.Words.Contains(a)) : Has(installer.Letters, installer.Options) ? -1 : args.Count;
        if ((from < 0 && installer.Words.Length > 0) || Has(installer.NotLetters, installer.Not))
            return;

        foreach (var given in args[Math.Min(from + 1, args.Count)..].Where(a => !IsOption(a)))
        {
            var file = given.StartsWith("file://", StringComparison.Ordinal) ? given[7..] : given;
            if (IsAddress(file) || file.StartsWith(BashMarks.Fetched) || ContentOf(file, scope, input).Contains(BashMarks.Fetched, StringComparison.Ordinal))
                RunsDownload(file, scope);
            // A word that is no path is a package of a repository, where the program takes those.
            else if ((installer.Words.Length == 0 || file.Contains('/', StringComparison.Ordinal)) && MayBeDownload(file, scope))
                Unclear();
            // "dpkg -R" takes a folder, for the packages in it.
            else if (Has("R", ["--recursive"]) && DownloadsAt(Resolved($"{file}/{Deep}", scope)).Count > 0)
                RunsDownload($"{file}/{Deep}", scope);
        }
    }

    // ---- scripts and languages ----------------------------------------------------------------

    private string RunFile(string file, List<string> args, Scope scope, string? input)
    {
        if (file.Contains(BashMarks.Fetched, StringComparison.Ordinal) || IsAddress(file))
        {
            RunsDownload();
            return Unknown;
        }

        var content = ContentOf(file, scope, input);
        if (content.Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload(file, scope);
        else if (!IsOfMachine(content))
            return Script(content, scope, null);
        else if (MayBeDownload(file, scope))
            Unclear();
        else if (Named(BashMarks.Written(file)[(file.LastIndexOf('/') + 1)..]) && !Rehearsed(args))
            Publishes();
        return OfMachine;
    }

    /// <summary>A language whose program may be given as text, read from what comes in, or named as a file.</summary>
    /// <param name="Code">The letters of the options that hold it as text.</param>
    /// <param name="Options">Its options, those with a value behind them.</param>
    /// <param name="Words">Words in front of a file that run it: "bun run a.ts".</param>
    /// <param name="Loads">The options whose value is a file that is run as well.</param>
    private sealed record Speech(string Code, Dictionary<string, int> Options, string[]? Words = null, string[]? Loads = null);

    private static readonly Speech Node = new(
        "ep", Options("", "-r --require --import --loader --experimental-loader -C --conditions --env-file --env-file-if-exists --input-type --title --icu-data-dir --openssl-config --test-name-pattern --test-reporter --test-reporter-destination --tsconfig"),
        Loads: ["-r", "--require", "--import", "--loader", "--experimental-loader"]);

    private static readonly Dictionary<string, Speech> Languages = new(StringComparer.Ordinal)
    {
        ["python"] = new("c", Options("", "-W -X --check-hash-based-pycs")),
        ["pypy"] = new("c", Options("", "-W -X")),
        ["perl"] = new("eE", Options("", "-I")),
        ["ruby"] = new("e", Options("", "-I -r -C -E"), Loads: ["-r"]),
        ["node"] = Node,
        ["nodejs"] = Node,
        ["tsx"] = Node with { Words = ["watch"] },
        ["ts-node"] = new("ep", Options("", "-r --require -P --project -C --compiler -O --compiler-options -I --ignore -D --ignore-diagnostics --cwd-mode"), Loads: ["-r", "--require"]),
        ["ts-node-esm"] = new("ep", Options("", "-r --require -P --project -C --compiler -O --compiler-options")),
        ["bun"] = new("ep", Options("", "-r --preload --import -c --config --cwd --env-file -d --define -l --loader --conditions --port --tsconfig-override --shell --filter -F"), Words: ["run"], Loads: ["-r", "--preload", "--import"]),
        ["deno"] = new("", Options("", "-c --config --import-map --location --env-file --seed --cert --ext"), Words: ["run", "serve"]),
        ["php"] = new("r", Options("", "-d -c -z -S -t -F --file"), Loads: ["-f", "--file"]),
        ["lua"] = new("e", Options("", "-l")),
        ["luajit"] = new("e", Options("", "-l")),
        ["Rscript"] = new("e", Options("")),
        ["julia"] = new("eE", Options("", "-J --sysimage -t --threads -p --procs -L --load --project"), Loads: ["-L", "--load"]),
        ["osascript"] = new("e", Options("", "-l")),
        ["tclsh"] = new("", Options("", "-encoding")),
        ["expect"] = new("c", Options("")),
        ["pwsh"] = new("c", Options("", "-ExecutionPolicy -ep -ex -WorkingDirectory -wd -Version -ConfigurationName -OutputFormat -InputFormat -WindowStyle -SettingsFile"), Loads: ["-File", "-f"]),
        ["go"] = new("", Options("", "-tags -ldflags -gcflags -mod -exec -C"), Words: ["run"]),
    };

    private static string? LanguageOf(string name)
    {
        name = Languages.ContainsKey(name) ? name : name.TrimEnd("0123456789.".ToCharArray());
        return Languages.ContainsKey(name) ? name : null;
    }

    private string Language(string name, List<string> args, Scope scope, string? input)
    {
        var speech = Languages[name];
        if (name is "bun" or "deno" && Publishing(name, args, scope) is { } published)
            return published;
        var at = 0;
        // "bun run a.ts" runs that file; any other word of its own does something else.
        if (speech.Words is not null)
        {
            var word = Operands(args, speech.Options).FirstOrDefault();
            if (word is not null && speech.Words.Contains(word))
                args = [.. args[..args.IndexOf(word)], .. args[(args.IndexOf(word) + 1)..]];
            else if (name == "go")
                return OfMachine;
        }

        for (; at < args.Count; at++)
        {
            var arg = args[at];
            if (!IsOption(arg))
            {
                if (arg == "-")
                    break;
                if (name == "python" && arg[(arg.LastIndexOf('/') + 1)..] == "setup.py" && Published(args[(at + 1)..], "setup.py", scope) is { } packed)
                    return packed;
                // A script in another language is not read; that it was downloaded, or publishes by its name, is known without.
                return RunsProgram(arg, args, scope, input);
            }

            if (arg == "--")
                continue;
            // "-lc" holds the program as "-c" does, and pwsh's options are words behind one hyphen.
            var given = arg is "--eval" or "--print" or "-Command" || (arg[1] != '-' && !(name == "pwsh" && arg.Length > 2) && speech.Code.Contains(arg[^1], StringComparison.Ordinal));
            if (given)
            {
                if (at + 1 < args.Count && args[at + 1].Contains(BashMarks.Fetched, StringComparison.Ordinal))
                    RunsDownload();
                return Carries(args, scope, input) ? Fetched : Unknown;
            }

            if (name is "python" or "pypy" && arg[1] != '-' && arg[^1] == 'm' && !speech.Options.ContainsKey($"-{arg[1]}"))
                return at + 1 < args.Count ? Run(args[(at + 1)..], scope, input) : Unknown;
            var file = speech.Loads?.Contains(arg) == true && !speech.Options.ContainsKey(arg);
            var read = OptionsAt(args, ref at, speech.Options);
            if (file && at + 1 < args.Count)
                return RunsProgram(args[at + 1], args, scope, input);
            foreach (var (option, value) in read.Taken)
                if (value is not null && speech.Loads?.Contains(option) == true)
                    RunsIfDownload(value, scope);
        }

        if (input?.Contains(BashMarks.Fetched, StringComparison.Ordinal) == true)
            RunsDownload();
        return Unknown;
    }

    private string RunsProgram(string file, List<string> args, Scope scope, string? input)
    {
        if (file.Contains(BashMarks.Fetched, StringComparison.Ordinal) || IsAddress(file))
            RunsDownload();
        else if (ContentOf(file, scope, input).Contains(BashMarks.Fetched, StringComparison.Ordinal))
            RunsDownload(file, scope);
        else if (MayBeDownload(file, scope))
            Unclear();
        else if (Named(file[(file.LastIndexOf('/') + 1)..]) && !Rehearsed(args))
            Publishes();
        return Carries(args, scope, input) ? Fetched : OfMachine;
    }
}
