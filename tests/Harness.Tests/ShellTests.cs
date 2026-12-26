using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Shell;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The <c>shell</c> tool: absent unless the host has one; a command answers with its output and exit code; a long one goes on
/// in the background and reports to its conversation's inbox; and whatever ends a command ends all it started.
/// </summary>
public class ShellTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // A folder of the tests' own: the harness reads the variables of the project its shell stands in.
    private static readonly string Project = Directory.CreateTempSubdirectory("shell-tests-").FullName;

    private static HarnessFixture Fixture(params (string Key, string Value)[] settings)
    {
        var all = new Dictionary<string, string?>
        {
            ["Harness:Shell:Enabled"] = "true",
            ["Harness:Shell:Ask"] = "none",
            ["Harness:Shell:Directory"] = Project,
        };
        foreach (var (key, value) in settings)
            all["Harness:Shell:" + key] = value;
        return new HarnessFixture(all);
    }

    private static string Args(string command, string more = "") =>
        $$"""{"command":{{System.Text.Json.JsonSerializer.Serialize(command, ShellTestJson.Default.String)}}{{more}}}""";

    private static LocalHarness Harness(HarnessFixture fx) => fx.Services.GetRequiredService<LocalHarness>();

    // A turn whose model makes these calls of shell, one a step, read to its end.
    private static async Task<List<Frame>> TurnAsync(HarnessFixture fx, string hash, params string[] calls)
    {
        fx.Scheduler.Enqueue([.. calls.Select(c => Steps.Call((ShellTool.Name, c))), Steps.Say("Done.")]);
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m" + Guid.NewGuid().ToString("N"));
        return await stream.ReadToEndAsync();
    }

    private static Frame Success(IEnumerable<Frame> frames) => frames.Single(f => f.Type == FrameTypes.ToolSuccess);

    // The reports in the conversation's inbox, once there is one.
    private static async Task<PendingInput> ReportAsync(HarnessFixture fx)
    {
        var harness = Harness(fx);
        var changed = new SemaphoreSlim(0);
        void Changed(string _) => changed.Release();
        harness.WorkChanged += Changed;
        try
        {
            using var limit = new CancellationTokenSource(Patience);
            while (true)
            {
                if (harness.InboxOf("kgsm", Una, "c1").Inputs is [var one, ..])
                    return one;
                await changed.WaitAsync(limit.Token);
            }
        }
        finally
        {
            harness.WorkChanged -= Changed;
        }
    }

    private static async Task<int> PidAsync(string path)
    {
        using var limit = new CancellationTokenSource(Patience);
        while (true)
        {
            if (File.Exists(path) && int.TryParse(await File.ReadAllTextAsync(path, limit.Token), out var pid))
                return pid;
            await Task.Delay(10, limit.Token);
        }
    }

    // A killed process whose parent has not read its end yet is a zombie, which runs nothing.
    private static bool Runs(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)] != 'Z';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task GoneAsync(int pid)
    {
        using var limit = new CancellationTokenSource(Patience);
        while (Runs(pid))
            await Task.Delay(10, limit.Token);
    }

    // ---- whether there is one -----------------------------------------------------------------

    [Fact]
    public async Task A_host_that_does_not_switch_it_on_has_none_and_no_operator_can()
    {
        await using var plain = new HarnessFixture();
        await using var with = Fixture();
        await plain.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        await with.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));

        var tools = plain.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!.Prompt.Tools.Select(t => t.Name).ToList();
        tools.Should().NotContain(ShellTool.Name);
        plain.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!.Prompt.SystemPrompt.Should().NotContain("<environment>");
        with.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!.Prompt.SystemPrompt.Should()
            .Contain($"<environment>\nWorking directory: {Project}\nGit repository: no\nSystem: Linux, bash\n</environment>");
        with.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!.Prompt.Tools.Select(t => t.Name)
            .Where(t => t != ShellTool.Name).Should().Equal(tools, "the shell is the one difference");

        using var operators = plain.OperatorClient();
        (await operators.GetFromJsonAsync(HarnessRoutes.ToolSwitches, Json.ToolSwitchList))!.Tools.Should().NotContain(t => t.Name == ShellTool.Name);
        (await operators.PutAsJsonAsync(HarnessRoutes.ToolSwitchOf(ShellTool.Name), new ToolSwitchSet { On = true }, Json.ToolSwitchSet))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- a command ----------------------------------------------------------------------------

    [Fact]
    public async Task A_command_answers_with_both_streams_in_order_and_its_exit_code_and_a_failed_one_is_no_error()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var done = Success(await TurnAsync(fx, hash, Args("echo one; echo two >&2; echo three; exit 3")));

        done.Str("text").Should().Contain("one\ntwo\nthree\n</quoted>").And.EndWith("Exit code: 3");
        done.Str("outcome").Should().StartWith("exit 3");
        done.Data.TryGetProperty("isError", out var error).Should().Be(error.ValueKind == System.Text.Json.JsonValueKind.False);
    }

    [Fact]
    public async Task What_bash_says_of_a_command_it_cannot_parse_is_in_the_answer()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Success(await TurnAsync(fx, hash, Args("echo 'open"))).Str("text").Should().Contain("unexpected EOF").And.EndWith("Exit code: 2");
    }

    [Fact]
    public async Task A_command_reads_nothing_and_sees_none_of_the_harness_s_settings()
    {
        Environment.SetEnvironmentVariable("ShellTests__Secret", "hidden");
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var done = Success(await TurnAsync(fx, hash, Args("read -r line || echo no-input; env | grep -c ShellTests__")));

        done.Str("text").Should().Contain("no-input\n0\n");
    }

    [Fact]
    public async Task Long_output_shows_its_start_and_its_end_and_names_the_file_that_holds_all_of_it()
    {
        await using var fx = Fixture(("ResultChars", "400"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var text = Success(await TurnAsync(fx, hash, Args("seq 1 20000")))!.Str("text")!;

        text.Should().Contain("\n1\n2\n").And.Contain("\n20000\n").And.Contain("of 20000 lines left out").And.Contain("open it with read").And.NotContain("\n10000\n");
        text.Length.Should().BeLessThan(900);
        var file = System.Text.RegularExpressions.Regex.Match(text, @"All of it is in (\S+\.log)").Groups[1].Value;
        (await File.ReadAllLinesAsync(file)).Should().HaveCount(20000);
    }

    [Fact]
    public async Task A_command_that_prints_without_end_is_stopped()
    {
        await using var fx = Fixture(("MaxOutputBytes", "1048576"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, Args("yes"));

        Success(frames).Str("text").Should().Contain("it printed more than 1 MB");
    }

    [Theory]
    [InlineData("sleep 600")]
    [InlineData("setsid sleep 600")]
    public async Task What_a_command_leaves_running_ends_with_it(string left)
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");

        await TurnAsync(fx, hash, Args($"{left} > /dev/null & echo $! > {pid}; echo left"));

        await GoneAsync(await PidAsync(pid));
    }

    [Fact]
    public async Task A_command_past_its_timeout_is_stopped_with_all_it_started()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");

        var frames = await TurnAsync(fx, hash, Args($"echo begun; sleep 600 & echo $! > {pid}; wait", ",\"timeout\":1"));

        Success(frames).Str("text").Should().Contain("begun").And.MatchRegex(@"Stopped after [0-9.]+ (second|minute)s?, its time limit\.");
        await GoneAsync(await PidAsync(pid));
    }

    [Fact]
    public async Task Stopping_the_turn_ends_the_command_it_waits_for()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args($"sleep 600 & echo $! > {pid}; wait"))));
        await using var stream = await fx.OpenTurnAsync(hash);
        var turn = (await stream.UntilAsync(FrameTypes.TurnAdmitted)).Found.Str("turnId")!;
        var sleeping = await PidAsync(pid);

        Harness(fx).Cancel("kgsm", turn);

        await stream.ReadToEndAsync();
        await GoneAsync(sleeping);
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_tool_given_a_path_of_the_machine_says_the_shell_reaches_it_only_where_there_is_one()
    {
        await using var with = Fixture();
        await using var without = new HarnessFixture();
        foreach (var fx in new[] { with, without })
        {
            var hash = await fx.RegisterAsync(Profiles.Kgsm());
            fx.Scheduler.Enqueue(Steps.Call(("read", """{"path":"/work/bug"}""")), Steps.Say("Done."));
            await using var stream = await fx.OpenTurnAsync(hash);
            var text = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.ToolFailed).Str("text")!;
            text.Contains("read cannot open /work/bug. Use shell: cat /work/bug", StringComparison.Ordinal).Should().Be(fx == with);
        }
    }

    // ---- the working directory ----------------------------------------------------------------

    [Fact]
    public async Task A_cd_holds_for_the_conversation_s_later_commands_is_said_when_it_changes_and_reminded_next_turn()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var inner = Directory.CreateDirectory(Path.Combine(fx.Root, "a b")).FullName;

        var frames = (await TurnAsync(fx, hash, Args($"cd '{inner}' && false"), Args("pwd"), Args("X=1; echo same")))
            .Where(f => f.Type == FrameTypes.ToolSuccess).Select(f => f.Str("text")!).ToList();

        frames[0].Should().EndWith($"Exit code: 1\nWorking directory: {inner}", "as in a terminal, the folder is changed whatever came after");
        frames[1].Should().Contain($"\n{inner}\n").And.EndWith("Exit code: 0", "it is said only when it changes");
        await TurnAsync(fx, hash, Args("echo again"));
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.User).Content
            .Should().Contain($"Working directory: {inner}\n</system-reminder>");

        Directory.Delete(inner);
        Success(await TurnAsync(fx, hash, Args("pwd"))).Str("text").Should()
            .Contain($"{inner} no longer exists. Working directory: {Project}");
    }

    [Fact]
    public async Task A_file_tool_takes_a_relative_path_from_the_folder_the_next_command_starts_in()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Args("echo heron"));
        var printed = Directory.EnumerateFiles(fx.Root, "*", SearchOption.AllDirectories)
            .First(f => Path.GetFileName(f) != "directory" && f.Contains("/shell/") && File.ReadAllText(f).Contains("heron"));
        await TurnAsync(fx, hash, Args($"cd '{Path.GetDirectoryName(printed)}'"));

        fx.Scheduler.Enqueue(Steps.Call(("read", $$"""{"path":"{{Path.GetFileName(printed)}}"}""")), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "relative");

        Success(await stream.ReadToEndAsync()).Str("text").Should().Contain("heron");
    }

    [Fact]
    public async Task A_folder_that_is_a_link_is_no_change_of_folder()
    {
        var target = Directory.CreateTempSubdirectory().FullName;
        var link = target + "-link";
        Directory.CreateSymbolicLink(link, target);
        await using var fx = Fixture(("Directory", link + "/"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Success(await TurnAsync(fx, hash, Args("pwd"))).Str("text").Should().Contain($"\n{link}\n").And.EndWith("Exit code: 0");
    }

    [Fact]
    public async Task Another_conversation_starts_in_the_host_s_folder()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Args("cd /usr"));

        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("pwd"))), Steps.Say("Done."));
        await using var other = await fx.OpenTurnAsync(hash, messageId: "other", conversation: "c2");

        Success(await other.ReadToEndAsync()).Str("text").Should().NotContain("/usr");
    }

    // ---- exit codes ---------------------------------------------------------------------------

    [Theory]
    [InlineData("echo a | grep b", "Exit code: 1 (no matches)")]
    [InlineData("(exit 128) | cat", "Exit code: 0 (of the last command in the pipe; an earlier one ended with 128)")]
    [InlineData("yes | head -1", "Exit code: 0")]
    [InlineData("no-such-program-here", "Exit code: 127 (command not found)")]
    [InlineData("exit 4", "Exit code: 4")]
    public async Task An_exit_code_that_misleads_says_what_it_means(string command, string line)
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Success(await TurnAsync(fx, hash, Args(command))).Str("text").Should().EndWith("\n" + line);
    }

    // ---- the saved output ---------------------------------------------------------------------

    [Fact]
    public async Task Read_opens_the_file_a_long_output_is_in_for_its_own_conversation_alone()
    {
        await using var fx = Fixture(("ResultChars", "400"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var text = Success(await TurnAsync(fx, hash, Args("seq 1 20000"))).Str("text")!;
        var file = System.Text.RegularExpressions.Regex.Match(text, @"All of it is in (\S+\.log)").Groups[1].Value;

        foreach (var conversation in new[] { "c1", "c2" })
        {
            fx.Scheduler.Enqueue(Steps.Call(("read", $$"""{"path":"{{file}}","offset":12345,"limit":1}""")), Steps.Say("Done."));
            await using var stream = await fx.OpenTurnAsync(hash, messageId: "read-" + conversation, conversation: conversation);
            (await stream.ReadToEndAsync()).Any(f => f.Type == FrameTypes.ToolSuccess && f.Str("text")!.Contains("12345: 12345", StringComparison.Ordinal))
                .Should().Be(conversation == "c1");
        }
    }

    // ---- asking -------------------------------------------------------------------------------

    [Theory]
    [InlineData(PermissionReplies.Once, "ran")]
    [InlineData(PermissionReplies.Reject, null)]
    public async Task A_command_asks_first_showing_itself_whole_and_runs_only_when_allowed(string reply, string? wrote)
    {
        await using var fx = Fixture(("Ask", "every"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var file = Path.Combine(fx.Root, "wrote");
        var command = $"printf ran > {file}";
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args(command))), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash);
        var turn = (await stream.UntilAsync(FrameTypes.TurnAdmitted)).Found.Str("turnId")!;
        var asked = (await stream.UntilAsync(FrameTypes.PermissionAsked)).Found.Data.GetProperty("request");
        asked.GetProperty("summary").GetString().Should().Be(command);
        asked.GetProperty("always").EnumerateArray().Select(p => p.GetString()).Should().Equal(command);
        File.Exists(file).Should().BeFalse();

        using var client = fx.Client();
        await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(Una, turn, asked.GetProperty("requestId").GetString()!), new PermissionReplyPost { Reply = reply, Message = "as you like" },
            Json.PermissionReplyPost);
        await stream.ReadToEndAsync();

        (File.Exists(file) ? await File.ReadAllTextAsync(file) : null).Should().Be(wrote);
    }

    [Fact]
    public async Task A_command_with_a_wildcard_is_never_saved_and_a_conversation_offers_to_allow_every_command()
    {
        await using var fx = Fixture(("Ask", "every"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("ls *.none"))), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash);
        var asked = (await stream.UntilAsync(FrameTypes.PermissionAsked)).Found.Data.GetProperty("request");
        (asked.TryGetProperty("always", out var always) ? always.GetArrayLength() : 0).Should().Be(0, "a saved * would allow more than was seen");

        var set = await client.PostAsJsonAsync(
            HarnessRoutes.ConversationRules(Una, "c1"), new ConversationRulePost { Permission = ShellTool.Name, Allowed = true }, Json.ConversationRulePost);

        set.EnsureSuccessStatusCode();
        (await stream.ReadToEndAsync()).Should().Contain(f => f.Type == FrameTypes.ToolSuccess, "the rule lets the waiting command go on");
    }

    [Fact]
    public async Task A_command_that_kills_by_a_word_of_its_own_does_not_find_itself()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var word = "needle" + Guid.NewGuid().ToString("N");

        Success(await TurnAsync(fx, hash, Args($"pkill -f {word}; echo went on"))).Str("text").Should().Contain("went on").And.EndWith("Exit code: 0");
    }

    [Fact]
    public async Task A_long_command_is_run_whole()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Success(await TurnAsync(fx, hash, Args($"wc -c <<'END'\n{new string('x', 300_000)}\nEND"))).Str("text").Should().Contain("300001");
    }

    // ---- the background -----------------------------------------------------------------------

    [Fact]
    public async Task A_background_command_answers_at_once_and_reports_its_end_to_the_inbox()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var go = Path.Combine(fx.Root, "go");

        var started = Success(await TurnAsync(fx, hash, Args($"until [ -e {go} ]; do sleep 0.01; done; echo built; exit 2", ",\"background\":true")));

        started.Str("text").Should().StartWith("Running in the background as sh_").And.Contain("the person does not need to ask");
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();

        await File.WriteAllTextAsync(go, "");
        var report = await ReportAsync(fx);

        report.Text.Should().StartWith("<background-result kind=\"shell\"").And.Contain("state=\"completed\"").And.Contain("has ended. Tell the person the result").And.Contain("built").And.Contain("Exit code: 2");
        report.Source!.Kind.Should().Be(InputSources.Shell);
        var end = report.Source.Reports.Should().ContainSingle().Subject;
        end.Id.Should().StartWith("sh_");
        end.Text.Should().Contain("built").And.Contain("Exit code: 2").And.NotContain("Tell the person", "that is said to the model");
        Directory.GetFiles(Path.Combine(fx.Root, "shell"), "*.json", SearchOption.AllDirectories).Should().BeEmpty("it has been told");
    }

    [Fact]
    public async Task A_command_that_outlasts_the_wait_goes_on_in_the_background()
    {
        await using var fx = Fixture(("ForegroundWait", "00:00:00.05"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var go = Path.Combine(fx.Root, "go");

        var moved = Success(await TurnAsync(fx, hash, Args($"until [ -e {go} ]; do sleep 0.01; done; echo passed")));
        await File.WriteAllTextAsync(go, "");

        moved.Str("text").Should().Contain("so it continues in the background as sh_");
        (await ReportAsync(fx)).Text.Should().Contain("passed").And.Contain("Exit code: 0");
    }

    [Theory]
    [InlineData("""{"command":"stop ID"}""")]
    [InlineData("""{"command":"kill ID"}""")]
    public async Task The_model_stops_a_background_command_by_its_id_and_reads_what_it_printed_with_no_report_after(string call)
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");
        var started = Success(await TurnAsync(fx, hash, Args($"echo serving; echo $$ > {pid}; sleep 600", ",\"background\":true")));
        var id = System.Text.RegularExpressions.Regex.Match(started.Str("text")!, "sh_[0-9a-f]+").Value;
        var serving = await PidAsync(pid);

        var stopped = Success(await TurnAsync(fx, hash, call.Replace("ID", id, StringComparison.Ordinal)));

        stopped.Str("text").Should().StartWith($"Stopped {id}").And.Contain("serving");
        await GoneAsync(serving);
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ampersand_after_a_background_command_does_not_end_it_and_stop_works_within_a_longer_one()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");
        var started = Success(await TurnAsync(fx, hash, Args($"echo $$ > {pid}; sleep 600 &", ",\"background\":true")));
        var id = System.Text.RegularExpressions.Regex.Match(started.Str("text")!, "sh_[0-9a-f]+").Value;
        var serving = await PidAsync(pid);
        Runs(serving).Should().BeTrue();

        var stopped = Success(await TurnAsync(fx, hash, Args($"# start over\nstop {id}\necho next")));

        stopped.Str("text").Should().Contain($"Stopped {id}.\nnext");
        await GoneAsync(serving);
        while (fx.Services.GetRequiredService<ShellBook>().Busy)
            await Task.Delay(10);
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty("the model stopped it itself");
    }

    [Fact]
    public async Task A_promise_to_report_a_command_in_the_background_stands_and_one_with_nothing_running_is_corrected()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        const string promise = "The tests are running. I'll let you know as soon as they finish.";

        async Task<string> ReplyAsync(string more)
        {
            fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("sleep 600", more))), Steps.Say(promise), Steps.Say(promise), Steps.Say(promise));
            await using var stream = await fx.OpenTurnAsync(hash, messageId: "m" + more.Length);
            return (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal).Str("text")!;
        }

        (await ReplyAsync(",\"timeout\":1")).Should().Contain("nothing is set up to follow up");
        (await ReplyAsync(",\"background\":true")).Should().Be(promise);
    }

    [Fact]
    public async Task A_monitor_of_a_command_is_answered_that_none_is_needed()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Scheduler.Enqueue(Steps.Call(("monitor", """{"description":"the tests","prompt":"tell","repeat":false,"watch":"shell(command='make test')"}""")), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash);

        Success(await stream.ReadToEndAsync()).Str("text").Should().Contain("you are woken with a background command's result when it ends");
    }

    [Fact]
    public async Task A_conversation_has_so_many_in_the_background_and_no_more()
    {
        await using var fx = Fixture(("MaxBackground", "1"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, Args("sleep 600", ",\"background\":true"), Args("sleep 601", ",\"background\":true"));

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("which is the maximum").And.Contain(": sleep 600");
    }

    [Theory]
    [InlineData("halt")]
    [InlineData("delete")]
    [InlineData("shutdown")]
    public async Task A_halt_a_deleted_conversation_and_the_harness_ending_end_what_runs_in_the_background(string how)
    {
        var fx = Fixture();
        await using var _ = fx;
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var pid = Path.Combine(fx.Root, "pid");
        await TurnAsync(fx, hash, Args($"sleep 600 & echo $! > {pid}; wait", ",\"background\":true"));
        var running = await PidAsync(pid);

        switch (how)
        {
            case "halt":
                using (var client = fx.Client())
                    (await client.PostAsync(HarnessRoutes.Halt, null)).EnsureSuccessStatusCode();
                break;
            case "delete":
                await Harness(fx).DeleteConversationAsync("kgsm", Una, "c1", CancellationToken.None);
                break;
            default:
                fx.Services.GetRequiredService<ShellBook>().Dispose();
                break;
        }

        await GoneAsync(running);
        if (how != "shutdown")
            Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty("nobody waits to hear of it");
    }

    [Fact]
    public async Task A_command_an_earlier_harness_s_end_cut_off_is_told_of_once()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var folder = Directory.CreateDirectory(Path.Combine(fx.Root, "shell", "of-c1")).FullName;
        var record = new ShellRecord("sh_1", "kgsm", Una, "Una", "c1", hash, "UTC", true, "make test", fx.Clock.GetUtcNow());
        // The harness looks for them as it starts, which goes on beside the test: it finds all of what was left, or nothing yet.
        await File.WriteAllTextAsync(Path.Combine(folder, "sh_1.log"), "12 of 40 passed\n");
        var written = Path.Combine(fx.Root, "record");
        await File.WriteAllTextAsync(written, System.Text.Json.JsonSerializer.Serialize(record, ShellJson.Default.ShellRecord));
        File.Move(written, Path.Combine(folder, "sh_1.json"));

        Harness(fx).RecoverCommands();
        Harness(fx).RecoverCommands();

        var told = Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Subject;
        told.Text.Should().Contain("state=\"cut-off\"").And.Contain("Run it again if its result is still needed").And.Contain("12 of 40 passed").And.Contain("make test");
        told.Source!.Reports!.Single().Text.Should()
            .StartWith("It did not finish: the assistant's service restarted and the command was stopped.\n").And.Contain("12 of 40 passed")
            .And.NotContain("Run it again");
    }

    [Fact]
    public async Task A_command_that_runs_while_the_harness_looks_for_what_was_cut_off_is_none_of_it()
    {
        var gate = Path.Combine(Path.GetTempPath(), "gate-" + Guid.NewGuid().ToString("N"));
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Args($"until [ -e {gate} ]; do sleep 0.01; done; echo it ended", ",\"background\":true"));

        Harness(fx).RecoverCommands();
        Harness(fx).InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
        await File.WriteAllTextAsync(gate, "");

        (await ReportAsync(fx)).Text.Should().Contain("state=\"completed\"").And.Contain("it ended");
        File.Delete(gate);
    }

    // ---- what is shown ------------------------------------------------------------------------

    [Fact]
    public void Terminal_codes_and_a_progress_bar_s_earlier_states_are_left_out()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "\u001b[32mok\u001b[0m\n10%\r50%\r100%\r\ndone\n");

        ShellOutput.Read(path, 1000, SecretSet.Empty).Should().Be("ok\n100%\ndone\n");
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class ShellTestJson : System.Text.Json.Serialization.JsonSerializerContext;
