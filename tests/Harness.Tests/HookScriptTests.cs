using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Hooks;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The scripts operators write as hooks: what they are given, what their answers do, and where they are kept.</summary>
public sealed class HookScriptTests
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static readonly Dictionary<string, string?> WithScripts = new() { ["Harness:Hooks:Scripts"] = "true" };

    private static PluginProfile Agent() =>
        Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("remove_server", ToolClasses.Write));

    private static HookWrite Script(string script, string point = "before-call") => new()
    {
        Title = "Ketchup stays", Point = point, Tool = point == "before-end" ? null : "remove_server", Script = script,
    };

    private static async Task<HarnessFixture> StartAsync(Dictionary<string, string?>? settings = null)
    {
        var fx = new HarnessFixture(settings ?? WithScripts);
        await fx.RegisterAsync(Agent());
        return fx;
    }

    private static async Task<HookList> ReadAsync(HttpResponseMessage answer)
    {
        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync(Json.HookList))!;
    }

    private static async Task<HookInfo> WriteAsync(HttpClient operators, HookWrite hook) =>
        (await ReadAsync(await operators.PostAsJsonAsync(HarnessRoutes.Hooks, hook, Json.HookWrite))).Hooks[^1];

    private static async Task<HookTried> TryAsync(HttpClient operators, HookWrite hook, string? arguments = null, string? text = null)
    {
        var answer = await operators.PostAsJsonAsync(
            HarnessRoutes.HookTrial, new HookTry { Hook = hook, Arguments = arguments, Text = text }, Json.HookTry);
        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync(Json.HookTried))!;
    }

    private const string KeepsKetchup = "if grep -q '\"tool_input\":{\"name\":\"ketchup\"}'; then echo 'Ketchup is never removed.' >&2; exit 2; fi";

    [Fact]
    public async Task A_script_stops_the_call_it_is_against_and_lets_another_run()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        var written = await WriteAsync(operators, Script(KeepsKetchup));

        (await TryAsync(operators, Script(KeepsKetchup), """{"name":"mustard"}""")).Outcome.Should().Be(HookTried.Passed);
        fx.Scheduler.Enqueue(Steps.Call(("remove_server", """{"name":"ketchup"}""")), Steps.Say("Ketchup stays."));
        await using var stream = await fx.OpenTurnAsync(hash: "");
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == FrameTypes.ToolCalled, "the agent never hears of it");
        var stopped = frames.Single(f => f.Type == FrameTypes.ToolFailed).Data.GetProperty("hook");
        (stopped.GetProperty("title").GetString(), stopped.GetProperty("answer").GetString()).Should().Be(("Ketchup stays", "refused"));
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Be(
            "Error: Refused: Ketchup is never removed.\nremove_server did not run and nothing was changed. "
            + "This is a rule of this host, not a question for the person: their confirmation does not change it.");
        var turn = (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!.Entries.Single().Turn!;
        turn.Hooks.Should().ContainSingle().Which.Should().Match<HistoryHook>(h => h.Hook == written.Name && h.Answer == "refused");
        turn.Tools.Should().ContainSingle().Which.Hook!.Title.Should().Be("Ketchup stays", "the history says which call was stopped");
    }

    [Fact]
    public async Task An_answer_a_script_is_against_is_taken_back_and_written_again()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        await WriteAsync(operators, Script("if grep -q 'password'; then echo 'Leave the password out.' >&2; exit 2; fi", "before-end"));
        fx.Scheduler.Enqueue(Steps.Say("The password is 1234."), Steps.Say("Ask an operator for it."));

        await using var stream = await fx.OpenTurnAsync(hash: "");

        var frames = await stream.ReadToEndAsync();
        frames[^1].Str("text").Should().Be("Ask an operator for it.");
        frames.Single(f => f.Type == FrameTypes.TextReset).Data.GetProperty("hook").GetProperty("title").GetString().Should().Be("Ketchup stays");
        fx.Scheduler.Requests.Last().Messages[^1].Content.Should().Contain("taken back").And.Contain("Leave the password out.");
    }

    [Fact]
    public async Task A_script_that_fails_stops_the_work_and_is_mended_by_writing_it_again()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        var name = (await WriteAsync(operators, Script("echo 'no such list' >&2; exit 1"))).Name;
        fx.Scheduler.Enqueue(Steps.Call(("remove_server", """{"name":"ketchup"}""")));

        await using (var stream = await fx.OpenTurnAsync(hash: ""))
            (await stream.ReadToEndAsync())[^1].Str("message").Should().Be(
                "The hook \"Ketchup stays\" broke before remove_server ran, so it was not run.", "a script's own words are the operators'");

        (await fx.Client().GetStringAsync(HarnessRoutes.Conversation("user-1", "c1"))).Should().Contain("Ketchup stays").And.NotContain("no such list");
        (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks))).Hooks[^1].Broken!.Reason.Should().Be("its script ended with exit code 1: no such list");
        (await ReadAsync(await operators.PutAsJsonAsync(HarnessRoutes.HookTextOf(name), Script("exit 0"), Json.HookWrite))).Hooks[^1].Broken.Should().BeNull();
    }

    [Theory]
    [InlineData("exit 0", HookTried.Passed, null)]
    [InlineData("echo done", HookTried.Passed, null)]
    [InlineData("echo no >&2; exit 2", HookTried.Spoke, "no")]
    [InlineData("exit 2", HookTried.Spoke, "Ketchup stays")]
    [InlineData("""echo '{"decision":"block","reason":"not now"}'""", HookTried.Spoke, "not now")]
    [InlineData("""echo '{"hookSpecificOutput":{"permissionDecision":"deny","permissionDecisionReason":"not him"}}'""", HookTried.Spoke, "not him")]
    [InlineData("""echo '{"hookSpecificOutput":{"permissionDecision":"allow"}}'""", HookTried.Passed, null)]
    [InlineData("""echo '{"hookSpecificOutput":{"permissionDecision":"ask"}}'""", HookTried.Broke, "\"ask\"")]
    [InlineData("""echo '{"continue":false}'""", HookTried.Broke, "end the session")]
    [InlineData("echo '{oops'", HookTried.Broke, "cannot be read")]
    [InlineData("exit 3", HookTried.Broke, "exit code 3")]
    [InlineData("nosuchcommand", HookTried.Broke, "exit code 127: script: line 1: nosuchcommand")]
    [InlineData("#!/usr/bin/env python3\nimport json,sys\nsys.exit(json.load(sys.stdin)['tool_input']['name'] + ' stays')", HookTried.Broke, "ketchup stays")]
    [InlineData("if true\r\nthen\r\n  echo windows >&2; exit 2\r\nfi\r\n", HookTried.Spoke, "windows")]
    public async Task What_a_script_answers(string script, string outcome, string? says)
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();

        var tried = await TryAsync(operators, Script(script), """{"name":"ketchup"}""");

        tried.Outcome.Should().Be(outcome, tried.Reason);
        if (says is not null)
            (tried.Said ?? tried.Reason).Should().Contain(says);
    }

    [Fact]
    public async Task After_a_call_the_script_reads_the_result_and_its_words_stand_under_it()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();

        var tried = await TryAsync(
            operators, Script("grep -q '\"hook_event_name\":\"PostToolUse\".*\"tool_response\":\"3 players\"' && echo 'Tell them.' >&2 && exit 2", "after-call"), "{}", "3 players");

        tried.Said.Should().Be("Tell them.");
    }

    [Fact]
    public async Task Input_a_script_never_reads_is_no_failure()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();

        (await TryAsync(operators, Script("exit 0"), $$"""{"name":"{{new string('x', 300_000)}}"}""")).Outcome.Should().Be(HookTried.Passed);
    }

    [Fact]
    public async Task A_script_past_its_time_is_ended_with_what_it_started()
    {
        await using var fx = await StartAsync(new(WithScripts) { ["Harness:Hooks:Timeout"] = "00:00:01" });
        using var operators = fx.OperatorClient();
        var pid = Path.Combine(fx.Root, "pid");

        var tried = await TryAsync(operators, Script($"sleep 600 & echo $! > '{pid}'; wait"));

        tried.Reason.Should().Be("it did not answer within 1 seconds.");
        var child = (await File.ReadAllTextAsync(pid)).Trim();
        while (Directory.Exists($"/proc/{child}"))
            await Task.Delay(10);
    }

    [Fact]
    public async Task The_script_is_a_file_beside_the_knowledge_and_what_stands_there_is_what_runs()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        var written = await WriteAsync(operators, Script("pwd >&2; exit 2"));
        var folder = Path.Combine(fx.Root, "hooks", "kgsm");
        var file = Path.Combine(folder, written.Name);

        (await File.ReadAllTextAsync(file)).Should().Be("pwd >&2; exit 2\n");
        (await TryAsync(operators, Script("pwd >&2; exit 2"))).Said.Should().Contain(folder);
        await File.WriteAllTextAsync(file, "exit 0\n");
        (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks))).Hooks[^1].Script.Should().Be("exit 0\n");

        await ReadAsync(await operators.DeleteAsync(HarnessRoutes.HookOf(written.Name)));
        File.Exists(file).Should().BeFalse();
        Directory.GetFileSystemEntries(Path.Combine(fx.Root, "hooks", ".runs")).Should().BeEmpty("a run leaves nothing");
    }

    [Fact]
    public async Task A_coding_agent_s_scripts_run_in_the_folder_its_host_names()
    {
        var folder = Directory.CreateTempSubdirectory("hooks-").FullName;
        await using var fx = await StartAsync(new(WithScripts) { ["Harness:Hooks:Directory"] = folder });
        using var operators = fx.OperatorClient();

        (await TryAsync(operators, Script("pwd >&2; exit 2"))).Said.Should().Contain(folder);
        Directory.Delete(folder);
    }

    [Fact]
    public async Task A_script_never_sees_the_harness_s_own_settings()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();

        (await TryAsync(operators, Script("env | grep -v '^__' | grep '^[A-Za-z]*__' >&2 && exit 2; exit 0"))).Outcome.Should().Be(HookTried.Passed);
    }

    [Fact]
    public async Task A_host_that_runs_none_lists_none_and_takes_none()
    {
        await using var fx = await StartAsync([]);
        using var operators = fx.OperatorClient();

        (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks))).Scripts.Should().BeFalse();
        (await operators.PostAsJsonAsync(HarnessRoutes.Hooks, Script("exit 0"), Json.HookWrite)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await operators.PostAsJsonAsync(HarnessRoutes.HookTrial, new HookTry { Hook = Script("exit 0") }, Json.HookTry))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Only_an_operator_tries_one_and_the_list_says_what_each_tool_takes()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        using var person = fx.Client();

        (await person.PostAsJsonAsync(HarnessRoutes.HookTrial, new HookTry { Hook = Script("exit 0") }, Json.HookTry)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var list = await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks));
        list.Scripts.Should().BeTrue();
        list.Tools.Select(t => t.Name).Should().Contain("remove_server").And.NotContain("question");
        list.Tools.Should().OnlyContain(t => t.Description != "" && t.Parameters.GetProperty("type").GetString() == "object");
    }

    [Fact]
    public async Task A_script_that_could_not_work_is_refused_with_the_reason()
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        async Task<string> RefusedAsync(HookWrite hook)
        {
            var answer = await operators.PostAsJsonAsync(HarnessRoutes.Hooks, hook, Json.HookWrite);
            answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            return (await answer.Content.ReadFromJsonAsync(Json.HarnessError))!.Message!;
        }

        (await RefusedAsync(Script("exit 0") with { Title = " " })).Should().Contain("title");
        (await RefusedAsync(Script(" "))).Should().Contain("its script");
        (await RefusedAsync(Script("exit 0", "sometimes"))).Should().Contain("when it runs");
        (await RefusedAsync(Script("exit 0") with { Tool = null })).Should().Contain("the tool");
        (await RefusedAsync(Script("exit 0") with { Tool = "launch_rocket" })).Should().Contain("launch_rocket");
        (await RefusedAsync(Script("exit 0") with { Tool = "question" })).Should().Contain("question", "the loop stands on it");
        (await RefusedAsync(Script("exit 0", "before-end") with { Tool = "remove_server" })).Should().Contain("no tool");
    }

    [Theory]
    [InlineData("before-call")]
    [InlineData("after-call")]
    [InlineData("before-end")]
    public async Task What_a_new_script_begins_as_runs_and_reads_what_its_words_name(string point)
    {
        await using var fx = await StartAsync();
        using var operators = fx.OperatorClient();
        var start = (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks))).Starts.Single(s => s.Point == point).Script;
        (await TryAsync(operators, Script(start, point), """{"name":"ketchup"}""", "words")).Outcome.Should().Be(HookTried.Passed);

        var held = point == "before-end" ? "turn" : "call";
        foreach (var field in System.Text.RegularExpressions.Regex.Matches(start.Split('\n')[1], @"\.([a-z_]+[a-z])").Select(m => m.Groups[1].Value))
            (await TryAsync(operators, Script($"{start}jq -e 'has(\"{field}\")' <<< \"${held}\" >/dev/null && {{ echo yes >&2; exit 2; }}\nexit 3", point), "{}", "words"))
                .Said.Should().Be("yes", field);
    }
}
