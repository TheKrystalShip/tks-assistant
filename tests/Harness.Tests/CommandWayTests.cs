using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell.Commands;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The ways a command may go: what stands behind <c>&amp;&amp;</c>, <c>||</c> or in a branch may not have run, a <c>cd</c> whose folder
/// is not there leaves the shell where it was, and what follows an <c>exit</c> does not run. Nothing here is ever run.
/// </summary>
public class CommandWayTests
{
    private const string Push = AlwaysAskRules.Push;
    private const string Delete = AlwaysAskRules.Delete;
    private const string Unclear = AlwaysAskRules.Unclear;

    private static CommandPlace Place(params string[] folders) =>
        new("/work/app", "/work/app", "/home/ana", name => name switch { "USER" => "ana", _ => null }) { Disk = new SaidDisk(folders) };

    private static string Met(string command, params string[] folders) =>
        string.Join(' ', CommandRules.Of(command, Place(folders)).Met.Select(f => f.Rule).Distinct().Order(StringComparer.Ordinal));

    // ---- a folder that may not be there -------------------------------------------------------

    [Theory]
    [InlineData("cd build; rm -rf *")]
    [InlineData("cd build 2>/dev/null; rm -rf ./*")]
    [InlineData("cd build\nrm -rf *")]
    [InlineData("cd build; find . -type f -delete")]
    [InlineData("(cd build; rm -rf -- *)")]
    [InlineData("pushd build; rm -rf *; popd")]
    [InlineData("[ -d build ] && cd build; rm -rf *")]
    [InlineData("if [ -d build ]; then cd build; fi; rm -rf *")]
    [InlineData("cd build || true; rm -rf *")]
    [InlineData("cd build || echo no; rm -rf *")]
    [InlineData("cd build && ls; rm -rf *")]
    [InlineData("cd build || return 1; rm -rf *")]
    [InlineData("cd \"$HOME/work/$(some-tool)\"; rm -rf *")]
    [InlineData("d=build; cd \"$d\"; rm -rf ./* .cache")]
    [InlineData("for d in a b; do cd $d; rm -rf *; cd ..; done")]
    [InlineData("rm -rf build; cd build; rm -rf *")]
    [InlineData("mv build old; cd build; rm -rf *")]
    [InlineData("go() { cd build; }; go; rm -rf *")]
    [InlineData("bash -c 'cd build; rm -rf *'")]
    [InlineData("! cd build && rm -rf *")]
    public void A_delete_behind_a_folder_that_may_not_be_there_asks(string command) => Met(command).Should().Contain(Delete);

    [Theory]
    [InlineData("cd build && rm -rf *")]
    [InlineData("cd build && make clean && rm -rf * && cd ..")]
    [InlineData("cd build || exit 1; rm -rf *")]
    [InlineData("cd build || exit; rm -rf *")]
    [InlineData("cd build || { echo no; exit 1; }\nrm -rf *")]
    [InlineData("set -e\ncd build\nrm -rf *")]
    [InlineData("set -euo pipefail; cd build; rm -rf *")]
    [InlineData("set -o errexit; cd build; rm -rf *")]
    [InlineData("bash -ec 'cd build; rm -rf *'")]
    [InlineData("if cd build; then rm -rf *; fi")]
    [InlineData("if ! cd build; then exit 1; fi; rm -rf *")]
    [InlineData("! cd build || rm -rf *")]
    [InlineData("f() { cd build || return 1; rm -rf *; }; f")]
    [InlineData("for d in a b c; do cd $d || continue; rm -rf *; cd ..; done")]
    [InlineData("while true; do cd build || break; rm -rf *; break; done")]
    [InlineData("mkdir -p build; cd build; rm -rf *")]
    [InlineData("rm -rf build; mkdir -p build/x; cd build; rm -rf *")]
    [InlineData("T=$(mktemp -d); cd \"$T\"; rm -rf *")]
    [InlineData("cd build; rm -rf dist node_modules")]
    [InlineData("cd build; make; cd ..; rm -rf dist")]
    public void One_that_runs_only_where_the_folder_is_does_not(string command) => Met(command).Should().BeEmpty();

    [Fact]
    public void A_folder_that_is_there_is_gone_to()
    {
        Met("cd build; rm -rf *", "/work/app/build").Should().BeEmpty();
        Met("cd build; [ -d src ] && cd src; rm -rf *", "/work/app/build", "/work/app/build/src").Should().BeEmpty();
        Met("set +e; cd build; rm -rf *").Should().Be(Delete);
        Met("ssh box 'cd /srv/x; rm -rf *'", "/srv/x").Should().Be(Delete, "it is another machine's disk");
    }

    [Fact]
    public void A_push_may_be_made_from_each_of_the_folders()
    {
        CommandRules.Of("cd ../other; git push", Place()).Met.Should().Equal(
            new CommandFinding(Push, "Push to a remote", "/work/other"), new CommandFinding(Push, "Push to a remote", "/work/app"));
        CommandRules.Of("if a; then cd ../other; fi; git push", Place("/work/other")).Met.Should().Equal(
            new CommandFinding(Push, "Push to a remote", "/work/other"), new CommandFinding(Push, "Push to a remote", "/work/app"));
        CommandRules.Of("rm -rf lib && ln -s ../other lib && cd lib && git push", Place("/work/app/lib")).Met.Should()
            .Contain(new CommandFinding(Push, "Push to a remote"), "the folder is not the one that was there");
    }

    [Fact]
    public void A_folder_a_loop_goes_on_to_is_not_known_in_its_next_turn()
    {
        foreach (var command in new[] { "while a; do git push; cd ..; done", "while a; do git push; until cd build; do sleep 1; done; done" })
            CommandRules.Of(command, Place()).Met.Should().Equal(new CommandFinding(Push, "Push to a remote", "/work/app"), new CommandFinding(Push, "Push to a remote"));
    }

    // ---- what is set on one way ---------------------------------------------------------------

    [Theory]
    [InlineData("D=~; [ -n \"$X\" ] && D=/tmp/x; rm -rf \"$D\"", "")]
    [InlineData("X=1; D=~; [ -n \"$X\" ] && D=/tmp/x; rm -rf \"$D\"", "")]
    [InlineData("D=~; a && D=/tmp/x; rm -rf \"$D\"", Delete)]
    [InlineData("D=~; if a; then D=/tmp/x; elif b; then D=/tmp/y; fi; rm -rf \"$D\"", Delete)]
    [InlineData("if a; then D=/tmp/x; else D=/tmp/y; fi; rm -rf \"$D\"/*", "")]
    [InlineData("case $x in a) D=/tmp/x;; *) D=/tmp/y;; esac; rm -rf \"$D\"/*", "")]
    [InlineData("case $x in a) D=/tmp/x;; b) D=/tmp/y;; esac; rm -rf \"$D\"/*", Delete)]
    [InlineData("[ -z \"$DIR\" ] && DIR=build; rm -rf \"$DIR\"/*", "")]
    [InlineData("[[ -z $DIR ]] && DIR=build; rm -rf \"$DIR\"/*", "")]
    [InlineData("if [ \"$DIR\" = \"\" ]; then DIR=build; fi; rm -rf \"$DIR\"/*", "")]
    [InlineData("[ -n \"$DIR\" ] || exit 1; rm -rf \"$DIR\"/*", "")]
    [InlineData("[ $# -gt 0 ] || { echo usage; exit 1; }; rm -rf build", "")]
    [InlineData("for f in a b; do [ -f $f ] || continue; D=/tmp/$f; done; rm -rf \"${D:-$HOME}\"", Delete)]
    [InlineData("f() { [ -f x ] && return; D=/tmp/x; }; D=~; f; rm -rf \"$D\"", Delete)]
    [InlineData("false && rm -rf ~; true || rm -rf ~", "")]
    [InlineData("false || rm -rf ~", Delete)]
    [InlineData("a && b || rm -rf ~", Delete)]
    [InlineData("exit 0; rm -rf ~", "")]
    [InlineData("D=/tmp/x; a || { D=~; exit 1; }; rm -rf \"$D\"", "")]
    [InlineData("(exit 1); rm -rf ~", Delete)]
    [InlineData("trap 'rm -rf ~' EXIT; exit 0", Delete)]
    [InlineData("exit; :\nrm -rf ~ | cat", "")]
    [InlineData("case $x in a) D=~;& b) rm -rf \"$D\";; esac", Delete)]
    [InlineData("case $x in a) D=~;; b) rm -rf \"$D\";; esac", "")]
    [InlineData("while a; do rm -rf \"$D\"; while b; do D=~; done; done", Unclear)]
    [InlineData("while a; do rm -rf \"$D\"; for i in 1 2; do D=~; done; done", Unclear)]
    public void What_is_set_or_run_on_one_way_alone_holds_there(string command, string rules)
    {
        // The first of them is certain either way: an empty variable is known to be empty.
        Met(command).Should().Be(command.StartsWith("D=~; [ -n", StringComparison.Ordinal) ? Delete : rules);
    }

    // ---- what a command prints on one way -----------------------------------------------------

    [Theory]
    [InlineData("D=$(git rev-parse --show-toplevel 2>/dev/null || pwd); rm -rf \"$D\"", Delete)]
    [InlineData("D=$(git rev-parse --show-toplevel 2>/dev/null || pwd); cd \"$D\" && rm -rf *", Delete)]
    [InlineData("D=$([ -d x ] && echo x || echo $HOME); rm -rf \"$D\"", Delete)]
    [InlineData("rm -rf \"$(if [ -f a ]; then echo /tmp/x; else echo ~; fi)\"", Delete)]
    [InlineData("rm -rf \"$([ -f a ] && echo /tmp/x || echo /tmp/y)\"", "")]
    [InlineData("PY=$(command -v python3 || command -v python); $PY -m pytest", "")]
    [InlineData("B=$(which chromium || which google-chrome || echo firefox); $B --headless http://localhost:3000", "")]
    [InlineData("N=$(grep -c x a.txt || true); M=$(grep -c x b.txt || true); echo $N $M", "")]
    public void One_of_two_things_printed_is_each_of_them(string command, string rules) => Met(command).Should().Be(rules);

    [Fact]
    public void The_project_s_folder_found_either_way_is_one_folder() =>
        CommandRules.Of("ROOT=$(git rev-parse --show-toplevel 2>/dev/null || pwd); cd \"$ROOT\" && git push", Place()).Met.Should()
            .Equal(new CommandFinding(Push, "Push to a remote", "/work/app"));

    // ---- many ways ----------------------------------------------------------------------------

    [Fact]
    public void Past_the_ways_that_are_told_apart_what_differs_is_not_known()
    {
        static string Sets(int n) => string.Concat(Enumerable.Range(0, n).Select(i => $"[ -f f{i} ] && V{i}=/tmp/{i}; "));

        Met(Sets(3) + "rm -rf \"$V2\"").Should().BeEmpty();
        Met(Sets(200) + "rm -rf \"$V199\"").Should().Be(Unclear);
        Met(Sets(200) + "echo \"$V199\"; rm -rf build; git push").Should().Be(Push);
    }
}
