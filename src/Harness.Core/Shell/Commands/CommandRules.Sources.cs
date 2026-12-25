using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Shell.Commands;

internal sealed partial class CommandRules
{
    // Where a system keeps the sources it installs packages from and the keys it trusts them by. Of a file beside them that has
    // another ending, as a copy kept there has, it takes no notice.
    private static readonly string[][] SourcePlaces =
    [
        .. new[]
        {
            "etc/apt/sources.list", "etc/apt/sources.list.d/*.list", "etc/apt/sources.list.d/*.sources", "etc/apt/trusted.gpg", "etc/apt/trusted.gpg.d/*", "etc/apt/keyrings/*",
            "etc/yum.repos.d/*.repo", "etc/zypp/repos.d/*.repo", "etc/pacman.conf", "etc/pacman.d/*", "etc/apk/repositories", "etc/apk/keys/*",
        }.Select(place => Parts(place.Replace('*', BashMarks.Star))),
    ];

    /// <summary>A program that adds a source of packages, or trusts the key of one.</summary>
    /// <param name="Ways">The words behind its options with which it does.</param>
    /// <param name="With">The options with which it does.</param>
    private sealed record Adder(string[] Ways, params string[] With);

    private static readonly Adder DnfAdds = new(["config-manager addrepo", "copr enable"], "--add-repo", "--repofrompath");

    private static readonly Dictionary<string, Adder> Adders = new(StringComparer.Ordinal)
    {
        ["dnf"] = DnfAdds, ["dnf5"] = DnfAdds, ["microdnf"] = DnfAdds, ["yum"] = DnfAdds, ["yum-config-manager"] = DnfAdds,
        ["zypper"] = new(["addrepo", "ar", "addservice", "as"], "--plus-repo"),
        ["flatpak"] = new(["remote-add"]),
        ["apt-key"] = new(["add"], "--recv-keys", "--recv-key", "--recv", "--fetch-keys", "--import"),
        ["rpm"] = new([], "--import"), ["rpmkeys"] = new([], "--import"),
        ["pacman-key"] = new([], "--lsign-key"),
    };

    private static readonly Dictionary<string, int> AdderOptions = Options(
        "-y -q -v -n -C -4 -6 --assumeyes --quiet --verbose --non-interactive --no-gpg-checks --gpg-auto-import-keys --refresh --best --nobest --allowerasing --user --system --if-not-exists",
        "-c --config -d -e -R --root --installroot --setopt --releasever --repo --repoid --enablerepo --disablerepo --exclude --installation --keyring --keyserver");

    private static readonly Dictionary<string, int> RepositoryOptions = Options(
        "-y --yes -n --no-update -u --update -s --enable-source -L --login -d --debug -m --massive-debug -r --remove -l --list --dry-run",
        "-c --component -p --pocket -P --ppa -C --cloud -U --uri -S --sourceslist -k --keyserver");

    // The parts of the system's own sources, which it only switches on.
    private static readonly HashSet<string> OwnParts = new(StringComparer.Ordinal) { "main", "universe", "multiverse", "restricted", "contrib", "non-free", "non-free-firmware" };

    private static readonly Dictionary<string, int> SedOptions = Options("-n -E -r -s -u -z -i --quiet --silent --regexp-extended --separate --unbuffered --null-data --debug --posix", "-e --expression -f --file -l --line-length");

    private void AddsSource() => Found(AlwaysAskRules.Source, "Add a package source");

    // What is written there adds one. Its name may be known only in part, and its folder has to be known.
    private void AddsSource(string path)
    {
        if (IsOfSources(path))
            AddsSource();
    }

    private bool IsOfSources(string path)
    {
        // All of them lie there, and most files elsewhere.
        if (!path.StartsWith("/etc/", StringComparison.Ordinal) || Parts(path) is not { Length: > 1 } parts)
            return false;
        parts[^1] = Sure(parts[^1]);
        // A folder of them that is written over as a whole holds what was put there.
        return SourcePlaces.Any(place => MayMeet(parts, place) || (IsPattern(place[^1]) && MayMeet(parts, place[..^1])));
    }

    private void Sources(string name, List<string> args, Scope scope)
    {
        switch (name)
        {
            case "add-apt-repository" or "apt-add-repository":
                var (adds, only) = (false, false);
                var given = Operands(args, RepositoryOptions, (option, _) =>
                {
                    only |= option is "-r" or "--remove" or "-l" or "--list" or "--dry-run";
                    adds |= option is "-P" or "--ppa" or "-C" or "--cloud" or "-U" or "--uri" or "-S" or "--sourceslist";
                });
                if (!only && (adds || given.Exists(g => !OwnParts.Contains(g))))
                    AddsSource();
                break;
            case "brew" when Operands(args, AdderOptions) is ["tap", var tap, .. var address] && (address.Count > 0 || !tap.StartsWith("homebrew/", StringComparison.Ordinal)):
                AddsSource();
                break;
            case "sed":
                EditsSource(args, scope);
                break;
            case "dd":
                foreach (var arg in args.Where(a => a.StartsWith("of=", StringComparison.Ordinal)))
                    AddsSource(Resolved(arg["of=".Length..], scope));
                break;
            case "gpg" or "gpg2":
                foreach (var file in Given(args, "-o", "--output"))
                    AddsSource(Resolved(file, scope));
                break;
        }

        if (Adders.TryGetValue(name, out var adder)
            && (args.Exists(a => adder.With.Contains(a.Split('=')[0])) || Does(Operands(args, AdderOptions)) || Does(Operands(args, AdderOptions, valued: true))))
            AddsSource();

        bool Does(List<string> words) => adder.Ways.Any(way => Says(way, words));
    }

    // "sed -i" adds one unless it only takes lines out, or puts words there that name no place: "s/^#//", "s/enabled=0/enabled=1/".
    private void EditsSource(List<string> args, Scope scope)
    {
        if (!args.Exists(a => a.StartsWith("--in-place", StringComparison.Ordinal) || (IsOption(a) && a[1] != '-' && a.TakeWhile(c => c is not ('e' or 'f')).Contains('i'))))
            return;
        var (scripts, read) = (new List<string>(), false);
        // Behind "-i" stands the ending of the copy that it keeps.
        var files = Operands([.. args.Select(a => a.StartsWith("-i", StringComparison.Ordinal) ? "-i" : a)], SedOptions, (option, value) =>
        {
            if (option is "-e" or "--expression")
                scripts.Add(value ?? "");
            read |= option is "-f" or "--file";
        });
        if (scripts.Count == 0 && !read && files.Count > 0)
        {
            scripts.Add(files[0]);
            files.RemoveAt(0);
        }

        if (read || scripts.SelectMany(s => s.Split(';', '\n')).Any(s => BashMarks.Unsure(s) || !NamesNoPlace().IsMatch(s)))
            foreach (var file in files)
                AddsSource(Resolved(file, scope));
    }

    // Each blank and each delimiter has one place in it, so that a long rule is read once from its start to its end.
    [GeneratedRegex(@"^\s*(?:(?:(?:\d+|\$|/(?:\\.|[^/\\])*/)(?:,(?:\d+|\$|/(?:\\.|[^/\\])*/))?\s*(?:!\s*)?)?(?:d|s(?<by>[/|,#:@!])(?:\\.|(?!\k<by>)[^\\])*\k<by>(?:(?!\k<by>)[^./:\\]|\\[0-9])*\k<by>[gpIi0-9]*)\s*)?$")]
    private static partial Regex NamesNoPlace();
}
