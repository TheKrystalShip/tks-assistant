using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    // ---- git ----------------------------------------------------------------------------------

    private static readonly Dictionary<string, int> PushOptions = Options(
        "-4 -6 -d -f -n -q -u -v --all --branches --mirror --tags --follow-tags --force --force-with-lease --force-if-includes --set-upstream --delete --prune --dry-run --porcelain --quiet --verbose --progress --no-verify --verify --atomic "
            + "--signed --no-signed --thin --no-thin --help -h --no-force-with-lease --ipv4 --ipv6",
        "-o --push-option --receive-pack --exec --repo --recurse-submodules -P --prefix");

    private string Git(List<string> args, Scope scope, string? input)
    {
        var inside = CopyOf(scope);
        inside.Unplaced |= Lookup("GIT_DIR", scope).Length > 0 || Lookup("GIT_WORK_TREE", scope).Length > 0;
        var at = 0;
        for (; at < args.Count && args[at].StartsWith('-'); at++)
        {
            if (args[at] == "-C" && at + 1 < args.Count)
                Enter(inside, args[++at]);
            else if (args[at].StartsWith("--git-dir", StringComparison.Ordinal) || args[at].StartsWith("--work-tree", StringComparison.Ordinal))
                (inside.Unplaced, at) = (true, args[at].Contains('=', StringComparison.Ordinal) ? at : at + 1);
            else if (args[at] is "-c" or "--namespace" or "--config-env" or "--exec-path" or "--super-prefix")
                at++;
        }

        if (at >= args.Count)
            return OfMachine;
        var rest = args[(at + 1)..];
        if (BashMarks.Unsure(args[at]))
        {
            Unclear();
            return Unknown;
        }

        switch (args[at])
        {
            case "push" or "send-pack":
                Pushes(null, rest, inside);
                return "";
            case "subtree" when rest.Contains("push"):
            case "lfs" when rest is ["push", ..]:
            case "svn" when rest is ["dcommit", ..]:
                Pushes("a remote", [.. rest.Where(r => r is not ("push" or "dcommit"))], inside);
                return "";
            case "submodule" when rest.IndexOf("foreach") is >= 0 and var each:
                // Each of them is a repository of its own.
                inside.Unplaced = true;
                return Script(Joined(' ', rest[(each + 1)..].SkipWhile(a => a.StartsWith('-'))), inside, input);
            case "bisect" when rest is ["run", ..]:
                return Run(rest[1..], inside, input);
            case "rebase":
                foreach (var script in Given(rest, "-x", "--exec"))
                    Script(script, inside, input);
                return "";
            case "filter-branch":
                foreach (var script in rest.Where((_, i) => i > 0 && rest[i - 1].EndsWith("-filter", StringComparison.Ordinal)))
                    Script(script, inside, input);
                return "";
            case "rev-parse" when rest.Contains("--show-toplevel"):
                // The nearest folder with a repository in it; the project's own, for one in the project.
                return (Within(inside.Directory, _place.Project) ? _place.Project : inside.Directory) + "\n";
            default:
                return OfMachine;
        }
    }

    // The values of an option in either form, "-x value" and "--exec=value".
    private static List<string> Given(List<string> args, string option, string longer)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if ((args[i] == option || args[i] == longer) && i + 1 < args.Count)
                values.Add(args[++i]);
            else if (args[i].StartsWith(longer + "=", StringComparison.Ordinal))
                values.Add(args[i][(longer.Length + 1)..]);
        }

        return values;
    }

    // A push to a remote, the one an option names or the first word, which "said" is told in the place of. Its folder is certain where
    // it is one of the repository's own remotes, in a folder that is what it was before the command.
    private void Pushes(string? said, List<string> args, Scope scope)
    {
        var rehearsed = false;
        string? remote = null;
        var words = Operands(args, PushOptions, (option, value) =>
        {
            rehearsed |= option is "-n" or "--dry-run" or "-h" or "--help";
            if (option == "--repo")
                remote = value;
        });
        remote = words.FirstOrDefault() ?? remote;
        if (rehearsed)
            return;
        var certain = !scope.Away && !scope.Unplaced && !BashMarks.Unsure(scope.Directory)
            && (remote is null || !(BashMarks.Unsure(remote) || remote.AsSpan().IndexOfAny(':', '/', '@') >= 0 || remote is "." or ".."))
            && !_folders.Any(f => !f.Value && Within(scope.Directory, f.Key));
        Found(AlwaysAskRules.Push, "Push to " + Said(said ?? remote), certain ? scope.Directory : null);

        static string Said(string? remote)
        {
            if (remote is null || BashMarks.Unsure(remote))
                return "a remote";
            // An address may hold a password, so only its host is said.
            if (Uri.TryCreate(remote, UriKind.Absolute, out var address) && address.Host.Length > 0)
                return address.Host;
            return remote.IndexOf('@', StringComparison.Ordinal) is >= 0 and var user ? remote[(user + 1)..].Split(':')[0] : remote;
        }
    }

    // GitHub's own program: what it downloads of a release, and a push of its own.
    private string Hosted(List<string> args, Scope scope)
    {
        var words = Operands(args, HostedOptions);
        if (words is ["release", "download", ..])
        {
            var folder = Given(args, "-D", "--dir").LastOrDefault() ?? ".";
            var names = Given(args, "-p", "--pattern");
            foreach (var file in Given(args, "-O", "--output") is { Count: > 0 } named ? named : names.Count > 0 ? [.. names.Select(n => $"{folder}/{Pattern(n)}")] : [$"{folder}/{Unknown}"])
                Keep(file, Fetched, scope);
            return "";
        }

        // What a build of the project's left, in the folder that is named or as some file of this one.
        if (words is ["run", "download", ..])
        {
            Downloads(Resolved(Given(args, "-D", "--dir").LastOrDefault() is { } into && into.TrimEnd('/') is not ("." or "") ? $"{into}/{Deep}" : $"./{Unknown}", scope));
            return "";
        }

        if (words is ["repo", "create", ..] && args.Contains("--push"))
        {
            // Its remote is one that was not there before.
            var inside = CopyOf(scope);
            inside.Unplaced = true;
            Pushes("a remote", [], inside);
        }

        // What it prints of a file is as the network has it.
        return words is ["api", ..] or ["gist", "view", ..] ? Fetched : OfMachine;
    }

    private static readonly Dictionary<string, int> HostedOptions = Options("--push --private --public --internal --clone --clobber --skip-existing --fill --draft --web", "-R --repo -p --pattern -D --dir -O --output -A --archive -s --source -r --remote -d --description -t --title -b --body -n --notes -F --notes-file");

    // ---- publishing ---------------------------------------------------------------------------

    private void Publishes() => Found(AlwaysAskRules.Publish, "Publish a package");

    // The name a project gives its own way of publishing: "publish", "publish:npm", "publish-packages.sh"; not "publish-local", which
    // goes no further than this machine, nor "publish:dry", which only says what it would do.
    private static bool Named(string name) =>
        name.StartsWith("publish", StringComparison.OrdinalIgnoreCase) && (name.Length == "publish".Length || !char.IsAsciiLetter(name["publish".Length]))
        && !name.Split('-', '_', ':', '.', '/').Any(part => part.ToLowerInvariant() is "local" or "dry" or "dryrun");

    // Whether a call only says what it would do. "-h" with a word behind it names a host.
    private static bool Rehearsed(List<string> args) => args.Where((arg, i) => arg is "--help"
        || (arg is "--dry-run" or "--dryrun" && !(i + 1 < args.Count && args[i + 1] == "false"))
        || (arg == "-h" && (i + 1 == args.Count || IsOption(args[i + 1])))).Any();

    private static readonly Dictionary<string, int> PackageOptions = Options(
        "-f -g -r -s -D -P", "-C --prefix --filter -F -w --workspace --cwd --dir --registry --tag --access --otp --config --project --directory --context -H --host --manifest-path --scope --userconfig -t --target --targets --configuration");

    private static readonly Dictionary<string, int> TaskOptions = Options("-B -d -e -i -k -n -q -r -R -s -S -t -v -w", "-C --directory -f --file -I -o -W --makefile --justfile --working-directory --taskfile --dir");

    private static readonly Dictionary<string, int> ContainerOptions = Options(
        "-a -D -q -v --all-tags --push --load --no-cache --pull --quiet --all --rm --debug",
        "-t --tag -f --file -c --context --config -H --host -l --log-level -p --project-name --project-directory --profile --env-file --platform --build-arg --build-context --target --builder -o --output --cache-from --cache-to --secret --ssh "
            + "--label --progress --set --metadata-file --iidfile --network -u --username --password --creds --src-creds --dest-creds --authfile --version --app-version --ca-file --cert-file --key-file --format --sign-by --digestfile");

    private static readonly Dictionary<string, int> OtherOptions = Options(
        "-q -v -x -y --execute --no-verify --allow-dirty --clean --snapshot --skip-duplicate --skip-existing --non-interactive --draft",
        "-C --directory --project --manifest-path --config --registry --repository --repository-url -r -s --source -k --api-key --symbol-api-key --symbol-source -p --package --index --publish-url -u --username --password --token --target "
            + "-t --title --timeout -R --repo --host -H --notes -n --notes-file -F --features -f -i --interval --config-file --skip -P --settings");

    private static Dictionary<string, int> OptionsOf(string publisher) => publisher switch
    {
        "npm" or "pnpm" or "yarn" or "bun" or "cnpm" or "lerna" or "changeset" or "changesets" or "nx" or "turbo" or "rush" => PackageOptions,
        "docker" or "podman" or "nerdctl" or "docker-compose" or "podman-compose" or "buildah" or "helm" or "oras" or "crane" or "skopeo" => ContainerOptions,
        _ => Tasked.Contains(publisher) ? TaskOptions : OtherOptions,
    };

    // How each program is told to publish: the words behind its options, "*" being any one of them.
    private static readonly Dictionary<string, string[]> Publishers = new(StringComparer.Ordinal)
    {
        ["npm"] = ["unpublish"], ["pnpm"] = ["unpublish"], ["yarn"] = ["npm publish"], ["bun"] = [], ["cnpm"] = ["publish"],
        ["lerna"] = [], ["changeset"] = ["publish"], ["changesets"] = ["publish"], ["semantic-release"] = [""], ["np"] = [""], ["release-it"] = [""], ["npm-publish"] = [""], ["rush"] = [], ["beachball"] = [], ["turbo"] = [], ["auto"] = ["shipit"],
        ["make"] = [], ["gmake"] = [], ["just"] = [], ["task"] = [], ["rake"] = ["release"], ["invoke"] = [], ["inv"] = [], ["nox"] = [], ["tox"] = [], ["poe"] = [], ["mage"] = [], ["composer"] = [], ["nx"] = [], ["gulp"] = [], ["grunt"] = [],
        ["gradle"] = [], ["gradlew"] = [], ["mvn"] = [], ["mvnw"] = [], ["sbt"] = [], ["lein"] = ["deploy"],
        ["cargo"] = ["publish", "workspaces publish", "ws publish"], ["poetry"] = ["publish"], ["uv"] = ["publish"], ["flit"] = ["publish"], ["hatch"] = ["publish"], ["pdm"] = ["publish"], ["rye"] = ["publish"], ["maturin"] = ["publish", "upload"],
        ["mise"] = ["run publish", "r publish"], ["deno"] = ["publish", "task publish"], ["jsr"] = ["publish"], ["vsce"] = ["publish"], ["ovsx"] = ["publish"], ["dart"] = ["pub publish"], ["flutter"] = ["pub publish"], ["twine"] = ["upload"], ["cabal"] = ["upload"], ["stack"] = ["upload"],
        ["setup.py"] = ["upload", "* upload", "* * upload", "* * * upload"], ["conda"] = ["upload"], ["anaconda"] = ["upload"], ["conan"] = ["upload"], ["luarocks"] = ["upload"], ["pod"] = ["trunk push", "repo push"],
        ["gem"] = ["push"], ["nuget"] = ["push"], ["dotnet"] = ["nuget push"], ["mix"] = ["hex.publish"], ["goreleaser"] = ["release"], ["snapcraft"] = ["upload", "push"],
        ["gh"] = ["release create", "release upload", "release edit"], ["glab"] = ["release create", "release upload"],
        ["docker"] = ["push", "image push", "manifest push", "plugin push", "compose push"], ["podman"] = ["push", "image push", "manifest push", "compose push"], ["nerdctl"] = ["push", "image push", "compose push"],
        ["docker-compose"] = ["push"], ["podman-compose"] = ["push"], ["buildah"] = ["push", "manifest push"], ["helm"] = ["push", "cm-push"], ["oras"] = ["push"], ["crane"] = ["push"], ["skopeo"] = [],
    };

    // Of those, the ones that run a project's own tasks, whose name says it: "make publish".
    private static readonly HashSet<string> Tasked = new(StringComparer.Ordinal)
    {
        "lerna", "rush", "beachball", "turbo", "make", "gmake", "just", "task", "rake", "invoke", "inv", "nox", "tox", "poe", "mage", "composer", "nx", "gulp", "grunt",
    };

    // Runs a tool of a JavaScript project by its bare name: "pnpm changeset publish".
    private static readonly HashSet<string> OfTools = new(StringComparer.Ordinal) { "pnpm", "yarn", "bun" };

    // What the command prints where it publishes; null for one that does not.
    private string? Publishing(string name, List<string> args, Scope scope)
    {
        if (Published(args, name, scope) is { } printed)
            return printed;
        if (!OfTools.Contains(name))
            return null;
        // Behind the options of the program that runs it, one of which may be new to this reading and have a value.
        foreach (var valued in new[] { false, true })
        {
            var tool = Operands(args, PackageOptions, valued: valued).SkipWhile(w => w is "run" or "exec").FirstOrDefault();
            if (tool is not (null or "npm" or "pnpm" or "yarn" or "bun") && Published(args[(args.IndexOf(tool) + 1)..], tool, scope) is { } said)
                return said;
        }

        return null;
    }

    private string? Published(List<string> args, string name, Scope scope)
    {
        if (!Publishers.TryGetValue(name, out var ways) || Rehearsed(args))
            return null;
        var options = new List<(string Name, string? Value)>();
        var words = Operands(args, OptionsOf(name), (option, value) => options.Add((option, value)));
        bool Has(params string[] names) => options.Any(o => names.Contains(o.Name));
        // An option that is not known may have the next word for its value.
        var publishes = Does(words) || Does(Operands(args, OptionsOf(name), valued: true));
        if (!publishes || Has("--snapshot", "--skip-publish") || options.Any(o => o.Name == "--skip" && o.Value?.Contains("publish", StringComparison.Ordinal) == true) || StaysHere(name, words, options, scope))
            return null;
        Publishes();
        return OfMachine;

        bool Does(List<string> words) => ways.Any(way => Says(way, words)) || name switch
        {
            "npm" or "pnpm" or "yarn" or "bun" =>
                words.Count > 0 && (Named(words[0]) || (words[0] is "run" or "run-script" && words.Count > 1 && Named(words[1]))
                    || (words[0] is "workspace" or "workspaces" or "recursive" or "multi" && words.Any(Named))),
            "nx" => words.Any(Named) || (words is ["release", ..] && !(words.Count > 1 && words[1] is "version" or "changelog" or "plan")) || words.Any(w => w.EndsWith(":publish", StringComparison.Ordinal))
                || options.Any(o => o is { Name: "-t" or "--target" or "--targets", Value: "publish" }),
            "gradle" or "gradlew" => words.Any(w => w[(w.LastIndexOf(':') + 1)..] is var task && task.StartsWith("publish", StringComparison.Ordinal) && !task.EndsWith("ToMavenLocal", StringComparison.Ordinal)),
            "mvn" or "mvnw" => words.Any(w => w is "deploy" or "release:perform" || w.StartsWith("deploy:", StringComparison.Ordinal)),
            "sbt" => words.SelectMany(w => w.Split(' ', ';', '/')).Any(w => w.TrimStart('+') is "publish" or "publishSigned" or "release" or "ci-release" or "sonatypeBundleRelease"),
            // "cargo +stable publish"; "cargo release" only says what it would do unless it is told to.
            "cargo" => (words is [var toolchain, "publish", ..] && toolchain.StartsWith('+')) || (words.Any(w => w is "release" or "smart-release") && Has("-x", "--execute")),
            "docker" or "podman" or "nerdctl" or "docker-compose" or "podman-compose" =>
                words is ["build" or "buildx" or "builder" or "compose" or "image", ..]
                    && (Has("--push") || options.Any(o => o.Name is "-o" or "--output" && o.Value is { } to && (to.Contains("push=true", StringComparison.Ordinal) || to.Contains("type=registry", StringComparison.Ordinal)))),
            "skopeo" => words is ["copy" or "sync", ..] && words[^1].StartsWith("docker://", StringComparison.Ordinal),
            _ => Tasked.Contains(name) && !(name is "make" or "gmake" or "just" or "task" or "rake" && Has("-n", "--just-print", "--recon")) && words.Any(Named),
        };
    }

    private static bool Says(string way, List<string> words) =>
        way.Length == 0 || (way.Split(' ') is var said && words.Count >= said.Length && said.Zip(words).All(s => s.First == "*" || s.First == s.Second));

    // Whether what is published goes to this machine alone: a registry on it, or a folder.
    private static bool StaysHere(string name, List<string> words, List<(string Name, string? Value)> options, Scope scope)
    {
        if (scope.Away)
            return false;
        if (name is "docker" or "podman" or "nerdctl" or "buildah" or "helm" or "skopeo" or "oras" or "crane")
        {
            var tags = options.Where(o => o is { Name: "-t" or "--tag", Value: not null }).Select(o => o.Value!).ToList();
            return tags.Count > 0 && words.Any(w => w is "build" or "bake") ? tags.All(IsLocal) : words.Count > 1 && IsLocal(words[^1]);
        }

        var registries = options.Where(o => o is { Name: "--registry" or "--repository-url" or "--publish-url" or "-s" or "--source" or "--index", Value: not null }).Select(o => o.Value!).ToList();
        return registries.Count > 0 && registries.All(r => IsLocal(r) || (name is "dotnet" or "nuget" && (r.StartsWith('/') || r.StartsWith('.'))));
    }

    // An address of this machine: "localhost:5000/x", "http://127.0.0.1:4873", "oci://localhost/charts".
    private static bool IsLocal(string address)
    {
        if (address.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme)
            address = address[(scheme + 3)..];
        var host = address.Split('/')[0];
        host = host.StartsWith('[') ? host.Split(']')[0] + "]" : host.Split(':')[0];
        return host is "localhost" or "[::1]" || host.EndsWith(".localhost", StringComparison.Ordinal) || (host.StartsWith("127.", StringComparison.Ordinal) && host.All(c => char.IsAsciiDigit(c) || c == '.'));
    }
}
