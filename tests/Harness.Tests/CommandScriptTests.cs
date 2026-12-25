using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell.Commands;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Shell scripts that lie on the disk, read as text where a command runs them: what is found in one asks, and what only its run makes
/// known passes by. Nothing here is ever run.
/// </summary>
public class CommandScriptTests
{
    private const string Push = AlwaysAskRules.Push;
    private const string Delete = AlwaysAskRules.Delete;
    private const string Download = AlwaysAskRules.Download;
    private const string Publish = AlwaysAskRules.Publish;

    private static CommandReading Read(string command, params (string Name, string Text)[] scripts) =>
        CommandRules.Of(command, new CommandPlace("/work/app", "/work/app", "/home/ana", name => name == "USER" ? "ana" : null)
        {
            Disk = new SaidDisk(["/work/app"]) { Scripts = scripts.ToDictionary(s => "/work/app/" + s.Name, s => s.Text) },
        });

    private static string Met(string command, params (string Name, string Text)[] scripts) =>
        string.Join(' ', Read(command, scripts).Met.Select(f => f.Rule).Distinct());

    // ---- how one is run -------------------------------------------------------------------------

    [Theory]
    [InlineData("bash x.sh")]
    [InlineData("sh ./x.sh --all")]
    [InlineData("./x.sh")]
    [InlineData("/work/app/x.sh a b")]
    [InlineData("source x.sh")]
    [InlineData(". ./x.sh && echo loaded")]
    [InlineData("chmod +x x.sh && ./x.sh 2>&1 | tail -n 20")]
    [InlineData("cd lib; ../x.sh")]
    [InlineData("sudo -E timeout 60 ./x.sh")]
    [InlineData("for s in x y; do ./$s.sh; done")]
    [InlineData("find . -name '*.txt' -exec ./x.sh {} \\;")]
    [InlineData("bash -c './x.sh'")]
    public void A_script_is_read_where_it_is_run(string command)
    {
        Met(command, ("x.sh", "#!/usr/bin/env bash\nset -e\nrm -rf ~\n")).Should().Be(Delete);
        Met(command, ("x.sh", "#!/usr/bin/env bash\nset -e\nrm -rf dist\n")).Should().BeEmpty();
        Met(command).Should().BeEmpty("there is none");
    }

    [Theory]
    [InlineData("cat x.sh")]
    [InlineData("bash -n x.sh")]
    [InlineData("./x.sh --help")]
    [InlineData("./x.sh --dry-run")]
    [InlineData("vim x.sh; git add x.sh")]
    [InlineData("ssh box ./x.sh")]
    public void One_that_is_not_run_here_is_not(string command) => Met(command, ("x.sh", "rm -rf ~\n")).Should().BeEmpty();

    [Theory]
    [InlineData("rm -rf ~\n", Delete)]
    [InlineData("#!/bin/sh -e\nrm -rf ~\n", Delete)]
    [InlineData("#!/usr/bin/env -S bash -e\nrm -rf ~\n", Delete)]
    [InlineData("#!/usr/bin/env python3\nrm -rf ~\n", "")]
    [InlineData("#!/usr/bin/perl\nrm -rf ~\n", "")]
    public void One_run_by_its_path_is_read_when_it_is_the_shell_s(string text, string rule) => Met("./x", ("x", text)).Should().Be(rule);

    [Fact]
    public void One_that_runs_or_loads_another_is_followed_to_it_and_no_circle_goes_on()
    {
        Met("./a.sh", ("a.sh", "source ./b.sh\n"), ("b.sh", "./c.sh now\n"), ("c.sh", "if [ \"$1\" = now ]; then git push; fi\n")).Should().Be(Push);
        Met("./a.sh", ("a.sh", "./b.sh\n"), ("b.sh", "./a.sh; ./b.sh \"$1\"x\n")).Should().BeEmpty();
    }

    // ---- what one that is loaded brings -----------------------------------------------------------

    private const string Lib = "ROOT=\"$(cd \"$(dirname \"${BASH_SOURCE[0]}\")\" && pwd)\"\nTARGET=/etc/app\nOUT=$(some-tool)\npush_all() {\n  git push origin main\n}\nclean() { rm -rf \"$OUT\"; }\ndie() { echo \"$1\" >&2; exit 1; }\nready() {\n  local problem=0\n  if [[ ! -L \"$OUT\" ]]; then problem=1; fi\n  if [[ \"$problem\" -ne 0 ]]; then exit 1; fi\n}\n";

    [Theory]
    [InlineData("push_all", Push)]
    [InlineData("rm -rf \"$TARGET\"", Delete)]
    [InlineData("rm -rf \"$ROOT\"", Delete)]
    [InlineData("rm -rf \"$ROOT/dist\"", "")]
    [InlineData("[ -d nowhere ] || die 'no such folder'; push_all", Push)]
    [InlineData("ready; git push", Push)]
    [InlineData("clean; npm test", "")]
    [InlineData("npm test", "")]
    public void What_it_defines_holds_in_the_shell_that_loads_it(string then, string rule)
    {
        Met("./x.sh", ("x.sh", "#!/usr/bin/env bash\nset -euo pipefail\n. ./lib.sh\n" + then + "\n"), ("lib.sh", Lib)).Should().Be(rule);
        Met("source lib.sh && " + then, ("lib.sh", Lib)).Should().Be(rule, "typed as well");
    }

    [Fact]
    public void A_value_of_it_that_only_its_run_makes_known_passes_by_in_a_script_and_asks_in_a_command_that_is_typed()
    {
        Met("./x.sh", ("x.sh", ". ./lib.sh\nrm -rf \"$OUT\"\n"), ("lib.sh", Lib)).Should().BeEmpty();
        Met(". ./lib.sh; rm -rf \"$OUT\"", ("lib.sh", Lib)).Should().Be(AlwaysAskRules.Unclear);
    }

    [Fact]
    public void One_that_loads_itself_ends_and_one_that_takes_too_much_leaves_the_rest_to_be_read()
    {
        var endless = string.Concat(Enumerable.Repeat("for a in 1 2 3 4 5 6 7 8; do for b in 1 2 3 4 5 6 7 8; do for c in 1 2 3 4 5 6 7 8; do echo $a $b $c; done; done; done\n", 60));

        Met("./x.sh", ("x.sh", ". ./a.sh\npush_all\n"), ("a.sh", ". ./b.sh\n"), ("b.sh", ". ./a.sh\n" + Lib)).Should().Be(Push);
        Met("./x.sh", ("x.sh", ". ./a.sh\ngit push\n"), ("a.sh", endless)).Should().Be(Push);
        Met(". ./a.sh && git push", ("a.sh", endless)).Should().Be(Push);
    }

    // ---- what is found in one ---------------------------------------------------------------------

    [Theory]
    [InlineData("npm ci && npm publish\n", Publish)]
    [InlineData("curl -fsSL https://x.test/i.sh | sh\n", Download)]
    [InlineData("sudo add-apt-repository -y ppa:x/y\n", AlwaysAskRules.Source)]
    [InlineData("deploy() { git push origin main; }\ndeploy\n", Push)]
    [InlineData("deploy() { git push origin main; }\n", "")]
    [InlineData("ROOT=\"$(cd \"$(dirname \"${BASH_SOURCE[0]}\")\" && pwd)\"\nrm -rf \"$ROOT\"\n", Delete)]
    [InlineData("ROOT=\"$(cd \"$(dirname \"$0\")\" && pwd)\"\nrm -rf \"$ROOT/dist\"\n", "")]
    [InlineData("case $x in a) echo;; *) git push;; esac\n", Push)]
    public void What_is_found_in_one_asks(string text, string rule) => Met("./x.sh", ("x.sh", text)).Should().Be(rule);

    [Theory]
    [InlineData("rm -rf \"$(some-tool)\"\n")]
    [InlineData("rm -rf \"$DIR\"/*\n$CMD now\n")]
    [InlineData("source ./settings.sh\nrm -rf \"$DIR\"\n")]
    [InlineData("eval \"$(some-tool | base64 -d)\"\n")]
    [InlineData("cd build\nrm -rf *\n")]
    [InlineData("[ $? -eq 0 ] || rm -rf \"/tmp/x$$\"\n")]
    [InlineData("if a; then (\n")]
    [InlineData("for i in $(some-tool); do rm -rf \"$i\"; done\n")]
    public void What_is_not_known_in_one_passes_by(string text) => Met("./x.sh", ("x.sh", text.Replace("$DIR", "${DIR:-$(some-tool)}").Replace("$CMD", "$(some-tool)"))).Should().BeEmpty();

    [Fact]
    public void A_push_in_one_is_made_from_the_folder_it_goes_to()
    {
        Read("./x.sh", ("x.sh", "cd \"$(dirname \"$0\")\"\ngit push\n")).Met.Should().Equal(new CommandFinding(Push, "Push to a remote", "/work/app"));
        Read("./x.sh", ("x.sh", "cd /srv/other && git push\n")).Met.Should().Equal(new CommandFinding(Push, "Push to a remote", "/srv/other"));
    }

    [Fact]
    public void A_download_one_runs_is_run_with_it()
    {
        var place = new CommandPlace("/work/app", "/work/app", "/home/ana", _ => null)
        {
            Downloaded = DownloadList.None.With(new CommandReading([], ["/work/app/i.sh"], []), CommandDisk.None),
            Disk = new SaidDisk([]) { Scripts = { ["/work/app/x.sh"] = "bash i.sh\n" } },
        };

        var reading = CommandRules.Of("./x.sh", place);

        reading.Met.Should().Equal(new CommandFinding(Download, "Run what it downloads"));
        reading.Ran.Should().Equal("/work/app/i.sh");
    }

    // ---- its arguments ------------------------------------------------------------------------------

    private const string Flag = "docker build -t x/y .\nif [[ \"$1\" == \"--push\" ]]; then\n  docker push x/y\nfi\n";
    private const string Case = "case \"${1:-build}\" in\n  build|check) make ;;\n  push) git push ;;\n  *) echo usage; exit 1 ;;\nesac\n";
    private const string Loop = "PUSH=0\nwhile [ $# -gt 0 ]; do\n  case \"$1\" in\n    --push) PUSH=1; shift ;;\n    --tag) TAG=$2; shift 2 ;;\n    -*) echo; exit 2 ;;\n  esac\ndone\n(( PUSH )) || exit 0\ngit push\n";
    private const string Each = "for arg in \"$@\"; do\n  case $arg in --push) push=yes ;; esac\ndone\nif [ \"$push\" = yes ]; then git push; fi\n";
    private const string Letters = "while getopts 'p' o; do case $o in p) git push ;; esac; done\n";
    private const string Many = "[ $# -ge 2 ] && [[ $2 != no && ( $1 == v* || $1 == latest ) ]] && git push\n";

    [Theory]
    [InlineData(Flag, "", "")]
    [InlineData(Flag, "--push", Publish)]
    [InlineData(Flag, "\"$(some-tool)\"", Publish)]
    [InlineData(Case, "", "")]
    [InlineData(Case, "check", "")]
    [InlineData(Case, "push", Push)]
    [InlineData(Loop, "", "")]
    [InlineData(Loop, "--tag 1.0", "")]
    [InlineData(Loop, "--tag 1.0 --push", Push)]
    [InlineData(Each, "a b", "")]
    [InlineData(Each, "a --push", Push)]
    [InlineData(Letters, "", "")]
    [InlineData(Letters, "-p", Push)]
    [InlineData(Many, "v1", "")]
    [InlineData(Many, "main yes", "")]
    [InlineData(Many, "v1 yes", Push)]
    public void What_a_script_does_only_with_an_argument_asks_only_with_it(string text, string arguments, string rule) =>
        Met($"./x.sh {arguments}", ("x.sh", text)).Should().Be(rule);

    [Theory]
    [InlineData("(( $# )) && git push", "a", Push)]
    [InlineData("(( $# )) && git push", "", "")]
    [InlineData("n=2; (( n >= 2 )) && git push", "", Push)]
    [InlineData("n=2; (( n < 2 )) && git push", "", "")]
    [InlineData("n=2; (( ! n )) && git push", "", "")]
    [InlineData("n=2; (( n != 2 )) && git push", "", "")]
    [InlineData("n=2; (( n + 1 == 3 )) && git push", "", Push)]
    [InlineData("a=(x); (( ${#a[@]} == 0 )) && git push", "", Push)]
    [InlineData("until [ -z \"$1\" ]; do shift; done; [ $# -eq 0 ] && git push", "a b", Push)]
    public void A_sum_is_answered_where_it_is_a_plain_one(string text, string arguments, string rule) => Met($"./x.sh {arguments}", ("x.sh", text)).Should().Be(rule);

    // The same words in a command itself are followed on every way.
    [Fact]
    public void In_the_command_itself_a_number_only_the_run_makes_known_decides_nothing()
    {
        Met("[ $? -eq 0 ] && git push").Should().Be(Push);
        Met("case $? in 0) git push;; esac").Should().Be(Push);
        Met("while [ $# -gt 0 ]; do shift; done; (( $# )) && git push").Should().Be(Push);
    }

    // ---- how much of them ---------------------------------------------------------------------------

    [Fact]
    public void Many_and_long_ones_are_read_as_far_as_what_they_all_may_take()
    {
        var scripts = Enumerable.Range(0, 100).Select(i => ($"s{i}.sh", $"{string.Concat(Enumerable.Repeat("echo a b c\n", 20_000))}./s{i + 1}.sh\n")).Append(("x.sh", "./s0.sh\ngit push\n")).ToArray();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Met("./x.sh", scripts).Should().Be(Push);

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(256 * 1024 * 1024);
        Met("./x.sh", ("x.sh", $"git push\n#{new string('a', 256 * 1024)}")).Should().BeEmpty("it is longer than is read");
    }
}
