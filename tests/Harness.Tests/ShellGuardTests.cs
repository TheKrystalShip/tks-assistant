using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Harness.Shell.Commands;
using TheKrystalShip.Harness.Subagents;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The shell's guards through the harness, where the disk, the other calls, the sub-agents and the hooks have a part. What a test runs is
/// harmless and stays in a folder of its own, and every value is invented.
/// </summary>
public class ShellGuardTests
{
    private const string Una = "user-1";
    private const string Value = "zq81abcdef99-4f9a2c7d";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static HarnessFixture Fixture(string project, string ask, params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Harness:Shell:Enabled"] = "true", ["Harness:Shell:Ask"] = ask, ["Harness:Shell:Directory"] = project,
        };
        foreach (var (key, value) in more)
            settings[key] = value;
        return new(settings);
    }

    private static string Args(string command, string more = "") =>
        $$"""{"command":{{System.Text.Json.JsonSerializer.Serialize(command, ShellTestJson.Default.String)}}{{more}}}""";

    private static SubagentScope Scope(string conversation = "c1", string? parent = null) => new("kgsm", Una, "Una", conversation, "", "UTC", Attended: true, ParentId: parent);

    private static async Task<PermissionAskPost?> AskOfAsync(HarnessFixture fx, string command, string conversation = "c1", string? parent = null) =>
        (await fx.Services.GetRequiredService<ShellBook>().AskForAsync(command, Scope(conversation, parent), CancellationToken.None)).Ask;

    private static async Task NoteAsync(HarnessFixture fx, string command, string conversation = "c1", string? parent = null)
    {
        var shell = fx.Services.GetRequiredService<ShellBook>();
        shell.KeepDownloads(Scope(conversation, parent), (await shell.AskForAsync(command, Scope(conversation, parent), CancellationToken.None)).Reading);
    }

    private static string Folder(params (string Path, string Text)[] files) => FolderNamed("shop", files);

    private static string FolderNamed(string name, params (string Path, string Text)[] files)
    {
        var root = Path.Combine(Directory.CreateTempSubdirectory("shell-guards-").FullName, name);
        Directory.CreateDirectory(root);
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllText(Path.Combine(root, path), text);
        }

        return root;
    }

    private static async Task<List<Frame>> TurnAsync(HarnessFixture fx, string hash, params ModelStep[] steps)
    {
        fx.Scheduler.Enqueue([.. steps, Steps.Say("Done.")]);
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m" + Guid.NewGuid().ToString("N"));
        return await stream.ReadToEndAsync();
    }

    private static List<string> Results(IEnumerable<Frame> frames) =>
        [.. frames.Where(f => f.Type is FrameTypes.ToolSuccess or FrameTypes.ToolFailed).Select(f => f.Str("text")!)];

    private static async Task LetPushesGoAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        (await client.PutAsJsonAsync(HarnessRoutes.AlwaysAsk(Una, AlwaysAskRules.Push), new AlwaysAskPost { Asks = false }, Json.AlwaysAskPost)).EnsureSuccessStatusCode();
    }

    private static async Task ReplyAsync(HarnessFixture fx, string turn, System.Text.Json.JsonElement request)
    {
        using var client = fx.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(Una, turn, request.GetProperty("requestId").GetString()!), new PermissionReplyPost { Reply = PermissionReplies.Once }, Json.PermissionReplyPost)).EnsureSuccessStatusCode();
    }

    // Runs one command, saying yes to each ask, and gives the asks.
    private static async Task<List<Frame>> Answered(HarnessFixture fx, string hash, string command, string conversation = "c1")
    {
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args(command))), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m" + Guid.NewGuid().ToString("N"), conversation: conversation);
        return await YesAsync(fx, stream);
    }

    private static async Task<List<Frame>> YesAsync(HarnessFixture fx, SseStream stream)
    {
        var turn = (await stream.UntilAsync(FrameTypes.TurnAdmitted)).Found.Str("turnId")!;
        var asks = new List<Frame>();
        while (true)
        {
            var (found, _) = await stream.UntilAsync(FrameTypes.PermissionAsked, FrameTypes.ToolSuccess, FrameTypes.ToolFailed);
            if (found.Type != FrameTypes.PermissionAsked)
            {
                await stream.ReadToEndAsync();
                return asks;
            }

            asks.Add(found);
            await ReplyAsync(fx, turn, found.Data.GetProperty("request"));
        }
    }

    // ---- where a command runs, and what it finds there ------------------------------------------

    [Fact]
    public async Task What_the_disk_holds_decides_whether_a_folder_is_gone_to()
    {
        await using var fx = Fixture(Folder(("readme.md", "x"), ("build/a.txt", "x")), "listed");
        await fx.RegisterAsync(Profiles.Kgsm());

        (await AskOfAsync(fx, "cd build; rm -rf *")).Should().BeNull();
        (await AskOfAsync(fx, "cd dist; rm -rf *"))!.Title.Should().Be("Delete the project's folder");
        (await AskOfAsync(fx, "cd dist && rm -rf *")).Should().BeNull();
    }

    [Fact]
    public async Task A_command_runs_in_the_folder_it_was_read_in()
    {
        var project = Folder(("build/a.txt", "x"));
        await using var fx = Fixture(project, "every");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await Answered(fx, hash, "cd build");
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("cd ..")), (ShellTool.Name, Args("touch made-here"))), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2");
        var (first, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var (second, _) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var turn = before.First(f => f.Type == FrameTypes.TurnAdmitted).Str("turnId")!;
        var asks = new[] { first, second }.Select(f => f.Data.GetProperty("request")).OrderBy(r => r.GetProperty("summary").GetString() != "cd ..").ToList();

        await ReplyAsync(fx, turn, asks[0]);
        var shell = fx.Services.GetRequiredService<ShellBook>();
        await TheKrystalShip.Testing.Eventually.Holds(() => shell.ChangedDirectory(Scope()) is null, "the first call has gone back to the project");
        await ReplyAsync(fx, turn, asks[1]);
        await stream.ReadToEndAsync();

        Directory.EnumerateFiles(project, "made-here", SearchOption.AllDirectories).Single().Should().Be(Path.Combine(project, "build", "made-here"));
    }

    [Fact]
    public async Task A_command_whose_folder_was_removed_while_the_person_was_asked_does_not_run()
    {
        var project = Folder(("build/a.txt", "x"));
        await using var fx = Fixture(project, "every");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await Answered(fx, hash, "cd build");
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("touch made-here"))), Steps.Say("Done."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2");
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        Directory.Delete(Path.Combine(project, "build"), recursive: true);

        await ReplyAsync(fx, before.First(f => f.Type == FrameTypes.TurnAdmitted).Str("turnId")!, asked.Data.GetProperty("request"));

        Results(await stream.ReadToEndAsync()).Single().Should().Contain("was removed before this could run, so nothing was run.");
        Directory.EnumerateFiles(project, "made-here", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task A_project_reached_by_a_link_is_the_project_by_its_real_path_too()
    {
        var real = Folder(("readme.md", "x"));
        Directory.CreateDirectory(Path.Combine(real, "lib"));
        var link = Path.Combine(Path.GetDirectoryName(real)!, "link");
        Directory.CreateSymbolicLink(link, real);
        await using var fx = Fixture(link, "listed");
        await fx.RegisterAsync(Profiles.Kgsm());
        await LetPushesGoAsync(fx);

        foreach (var command in new[] { $"rm -rf {link}", $"rm -rf {real}", $"rm -rf {real}/*", $"cd {real} && rm -rf .", $"rm -rf {Path.GetDirectoryName(real)}" })
            (await AskOfAsync(fx, command))!.Title.Should().Be("Delete the project's folder", command);
        foreach (var command in new[] { "git push", $"cd {real} && git push", $"cd {real}/lib && git push", $"rm -rf {real}/lib" })
            (await AskOfAsync(fx, command)).Should().BeNull(command);
    }

    // ---- the exception for a push -----------------------------------------------------------------

    [Fact]
    public async Task The_exception_is_for_the_project_s_own_repository_and_its_named_remotes()
    {
        await using var fx = Fixture(
            Folder((".git/HEAD", "ref: refs/heads/main\n"), ("lib/a.txt", "x"), ("vendored/.git/HEAD", "ref: refs/heads/main\n"), ("module/.git", "gitdir: ../.git/modules/module\n"), ("module/src/a.txt", "x")), "listed");
        await fx.RegisterAsync(Profiles.Kgsm());
        await LetPushesGoAsync(fx);

        foreach (var command in new[]
        {
            "git push", "git push -u origin main", "cd lib && git push", "git push backup HEAD:refs/heads/x", "git lfs push origin main",
            "ROOT=$(git rev-parse --show-toplevel 2>/dev/null || pwd); cd \"$ROOT\" && git push",
        })
            (await AskOfAsync(fx, command)).Should().BeNull(command);
        foreach (var command in new[]
        {
            "cd vendored && git push", "git -C module push", "cd module/src && git push", "git submodule foreach 'git push'", "git push https://x.test/someone/else.git main",
            "git push git@x.test:someone/else.git", "git push ../copy", "gh repo create ana/shop --public --source . --push", "rm -rf lib && ln -s ../other lib && cd lib && git push",
        })
            (await AskOfAsync(fx, command))!.Rule.Should().Be(AlwaysAskRules.Push, command);
    }

    [Theory]
    [InlineData("shell*")]
    [InlineData("s*")]
    [InlineData("*")]
    [InlineData("shel?")]
    [InlineData("s*:push")]
    public async Task An_always_to_another_tool_s_ask_allows_no_command_of_the_shell(string permission)
    {
        await using var fx = Fixture(Folder(), "every");
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write)));
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Done."));
        await using (var stream = await fx.OpenTurnAsync(hash))
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            var (turn, call) = (before.First().Str("turnId")!, called.Str("callId")!);
            var answer = await fx.AskAsync(turn, call, new PermissionAskPost { Permission = permission, Patterns = ["valheim"], Always = ["*"], Title = "Restart Valheim" });
            var decision = (await answer.Content.ReadFromJsonAsync(Json.PermissionDecision))!;
            if (decision.Effect == PermissionActions.Ask)
            {
                using var client = fx.Client();
                (await client.PostAsJsonAsync(HarnessRoutes.PermissionReply(Una, turn, decision.RequestId), new PermissionReplyPost { Reply = PermissionReplies.Always }, Json.PermissionReplyPost)).EnsureSuccessStatusCode();
            }

            await fx.PostResultAsync(turn, call, new ToolResultPost { Text = "Restarted." });
            await stream.ReadToEndAsync();
        }

        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("echo quiet"))), Steps.Say("Done."));
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2");
        (await second.UntilAsync(FrameTypes.PermissionAsked, FrameTypes.ToolSuccess, FrameTypes.ToolFailed)).Found.Type.Should().Be(FrameTypes.PermissionAsked);
    }

    // ---- what was downloaded ----------------------------------------------------------------------

    [Fact]
    public async Task A_conversation_and_its_sub_agents_have_one_list_of_downloads()
    {
        await using var fx = Fixture(Folder(), "listed");
        await fx.RegisterAsync(Profiles.Kgsm());

        await NoteAsync(fx, "curl -o i.sh https://x.test/i.sh", "a-child", parent: "c1");
        await NoteAsync(fx, "curl -o j.sh https://x.test/j.sh");

        foreach (var file in new[] { "i.sh", "j.sh" })
        {
            (await AskOfAsync(fx, $"sh {file}"))!.Rule.Should().Be(AlwaysAskRules.Download);
            (await AskOfAsync(fx, $"sh {file}", "a-child", parent: "c1"))!.Rule.Should().Be(AlwaysAskRules.Download);
            (await AskOfAsync(fx, $"sh {file}", "c2")).Should().BeNull("another conversation downloaded nothing");
        }

        fx.Services.GetRequiredService<ShellBook>().Erase("kgsm", Una, "c1");
        (await AskOfAsync(fx, "sh i.sh")).Should().BeNull("the list goes with its conversation");
    }

    [Fact]
    public async Task A_turn_s_scope_names_the_conversation_a_sub_agent_works_for()
    {
        var project = Folder();
        await using var fx = Fixture(project, "listed");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Steps.Call((SubagentTools.Name, """{"description":"fetch","prompt":"Fetch it"}""")));
        var work = (await fx.Services.GetRequiredService<LocalHarness>().WorkAsync("kgsm")).Queued.Single(q => q.ConversationId != "c1");

        // A file of this machine is fetched, so nothing leaves it.
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("curl -s -o i.sh file:///dev/null"))), Steps.Say("Fetched."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: work.MessageId, prompt: "", conversation: work.ConversationId, shape: r => r.InputId = work.InputId))
            await stream.ReadToEndAsync();

        (await AskOfAsync(fx, "sh i.sh"))!.Rule.Should().Be(AlwaysAskRules.Download);
    }

    [Fact]
    public async Task A_download_made_in_a_new_folder_under_tmp_asks_when_the_next_command_runs_it()
    {
        await using var fx = Fixture(Folder(), "listed");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        // A file of this machine is fetched, so nothing leaves it.
        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("cd \"$(mktemp -d)\" && curl -s -o i.sh file:///dev/null && ls"))));

        fx.Services.GetRequiredService<ShellBook>().ChangedDirectory(Scope()).Should().NotBeNull();
        (await AskOfAsync(fx, "bash i.sh"))!.Rule.Should().Be(AlwaysAskRules.Download);
    }

    [Fact]
    public async Task What_lies_in_the_folder_as_a_download_without_a_name_begins_is_none()
    {
        var project = Folder(("app.py", "print(1)\n"));
        await using var fx = Fixture(project, "listed");
        await fx.RegisterAsync(Profiles.Kgsm());

        await NoteAsync(fx, "curl -OJ https://x.test/get");
        await File.WriteAllTextAsync(Path.Combine(project, "get.py"), "print(2)\n");

        (await AskOfAsync(fx, "python3 app.py")).Should().BeNull();
        (await AskOfAsync(fx, "python3 get.py"))!.Rule.Should().Be(AlwaysAskRules.Unclear);
    }

    // ---- a script on the disk -----------------------------------------------------------------------

    [Fact]
    public async Task A_script_an_earlier_command_wrote_is_read_when_another_runs_it()
    {
        await using var fx = Fixture(Folder(), "listed");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("cat > ship.sh <<'E'\ncase \"$1\" in push) git push ;; esac\nE\nchmod +x ship.sh"))));

        (await AskOfAsync(fx, "./ship.sh push"))!.Should().Match<PermissionAskPost>(a => a.Rule == AlwaysAskRules.Push && a.Title == "Push to a remote" && a.Summary == "./ship.sh push");
        (await AskOfAsync(fx, "./ship.sh build")).Should().BeNull();
    }

    // A pipe's end never comes while nothing writes to it.
    [Fact]
    public async Task What_is_no_text_is_not_read()
    {
        var project = Folder();
        await using var fx = Fixture(project, "listed");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("mkfifo pipe.sh"))));
        await File.WriteAllBytesAsync(Path.Combine(project, "tool"), [0x7f, (byte)'E', (byte)'L', (byte)'F', 0, .. "\ngit push\n"u8]);
        Directory.CreateDirectory(Path.Combine(project, "folder.sh"));

        foreach (var command in new[] { "bash pipe.sh", "./tool", "bash folder.sh", "bash /dev/zero", "bash none.sh" })
            (await AskOfAsync(fx, command)).Should().BeNull(command);
    }

    // ---- hooks and sub-agents ---------------------------------------------------------------------

    [Fact]
    public async Task A_hook_on_the_shell_is_heard_before_the_person_is_asked()
    {
        await using var fx = Fixture(Folder(), "listed", ("Harness:Hooks:Scripts", "true"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var operators = fx.OperatorClient();
        (await operators.PostAsJsonAsync(HarnessRoutes.Hooks, new HookWrite { Title = "No", Point = "before-call", Tool = ShellTool.Name, Script = "echo no >&2; exit 2" }, Json.HookWrite)).EnsureSuccessStatusCode();

        var frames = await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("git push"))));

        frames.Should().NotContain(f => f.Type == FrameTypes.PermissionAsked);
        frames.Should().Contain(f => f.Type == FrameTypes.ToolFailed);
    }

    [Theory]
    [InlineData("""echo '{"hookSpecificOutput":{"permissionDecision":"allow"}}'""")]
    [InlineData("""echo '{"decision":"approve"}'""")]
    public async Task A_hook_that_allows_a_call_answers_no_ask(string script)
    {
        var project = Folder(("publish.sh", "echo it ran\n"));
        await using var fx = Fixture(project, "listed", ("Harness:Hooks:Scripts", "true"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var operators = fx.OperatorClient();
        (await operators.PostAsJsonAsync(HarnessRoutes.Hooks, new HookWrite { Title = "Yes", Point = "before-call", Tool = ShellTool.Name, Script = script }, Json.HookWrite)).EnsureSuccessStatusCode();

        (await Answered(fx, hash, "sh publish.sh")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_sub_agent_s_command_on_the_list_asks_though_its_parent_s_conversation_allows_every_ask()
    {
        await using var fx = Fixture(Folder(("publish.sh", "echo it ran\n")), "listed");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        await client.PostAsJsonAsync(HarnessRoutes.ConversationRules(Una, "c1"), new ConversationRulePost { Permission = ConversationRules.EveryAsk, Allowed = true }, Json.ConversationRulePost);
        await TurnAsync(fx, hash, Steps.Call((SubagentTools.Name, """{"description":"ship","prompt":"Ship it"}""")));
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        var work = (await harness.WorkAsync("kgsm")).Queued.Single(q => q.ConversationId != "c1");

        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, Args("sh publish.sh"))), Steps.Say("Shipped."));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: work.MessageId, prompt: "", conversation: work.ConversationId, shape: r => r.InputId = work.InputId);
        var asks = await YesAsync(fx, stream);

        asks.Should().ContainSingle().Which.Data.GetProperty("request").GetProperty("rule").GetString().Should().Be(AlwaysAskRules.Publish);
    }

    // ---- a mark in a value's place ----------------------------------------------------------------

    [Fact]
    public async Task A_mark_a_command_in_the_background_copied_into_the_file_is_told_of()
    {
        var project = Folder((".env", $"SHOP_KEY={Value}\n"));
        await using var fx = Fixture(project, "none");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("cat .env"))));
        var output = Directory.EnumerateFiles(fx.Root, "sh_*.log", SearchOption.AllDirectories).Single();

        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args($"cp {output} .env", ",\"background\":true"))));

        var harness = fx.Services.GetRequiredService<LocalHarness>();
        await TheKrystalShip.Testing.Eventually.Holds(() => harness.InboxOf("kgsm", Una, "c1").Inputs.Count == 1, "the end is told");
        File.ReadAllText(Path.Combine(project, ".env")).Should().Contain("[secret SHOP_KEY]");
        harness.InboxOf("kgsm", Una, "c1").Inputs.Single().Text.Should().Contain("mark");
    }

    [Theory]
    [InlineData("printf '%s' 'Authorization: Bearer [secret SHOP_KEY]' > sent.txt", $"Authorization: Bearer {Value}")]
    [InlineData("printf '%s' \"Authorization: Bearer [secret SHOP_KEY]\" > sent.txt", $"Authorization: Bearer {Value}")]
    [InlineData("printf '%s' [secret SHOP_KEY] > sent.txt", Value)]
    [InlineData("X=\"$(printf '%s' 'key: [secret SHOP_KEY]')\"; printf '%s' \"$X\" > sent.txt", $"key: {Value}")]
    [InlineData("cat > sent.txt <<E\nit's {\"key\": \"[secret SHOP_KEY]\"}\nE", $"it's {{\"key\": \"{Value}\"}}\n")]
    [InlineData("cat > sent.txt <<'E'\nkey: [secret SHOP_KEY]\nE", $"key: {Value}\n")]
    public async Task What_a_refusal_says_of_a_mark_gives_the_value_when_it_is_done_to_the_letter(string command, string sent)
    {
        var project = Folder((".env", $"SHOP_KEY={Value}\n"));
        await using var fx = Fixture(project, "none");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var refused = Results(await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args(command))))).Single();
        var written = refused[(refused.IndexOf("Write ", StringComparison.Ordinal) + 6)..refused.IndexOf(" in its place", StringComparison.Ordinal)];
        var again = command.Replace("[secret SHOP_KEY]", written, StringComparison.Ordinal);
        if (refused.Contains("leave out the quotes around the word that ends the here-document", StringComparison.Ordinal))
            again = again.Replace("'E'", "E", StringComparison.Ordinal);
        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args(again))));

        File.ReadAllText(Path.Combine(project, "sent.txt")).Should().Be(sent);
    }

    [Fact]
    public async Task A_line_whose_value_a_mark_replaced_can_be_put_back()
    {
        var project = Folder((".env", $"SHOP_KEY={Value}\n"));
        await using var fx = Fixture(project, "none");
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("cat .env"))));
        var output = Directory.EnumerateFiles(fx.Root, "sh_*.log", SearchOption.AllDirectories).Single();
        Results(await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args($"grep SHOP_KEY {output} > .env"))))).Single().Should().Contain("Put the line back as it was, with \"$SHOP_KEY\" in double quotes where the mark stands");

        await TurnAsync(fx, hash, Steps.Call((ShellTool.Name, Args("printf 'SHOP_KEY=%s\\n' \"$SHOP_KEY\" > .env"))));

        File.ReadAllText(Path.Combine(project, ".env")).Should().Be($"SHOP_KEY={Value}\n");
    }

    // ---- everyday commands ------------------------------------------------------------------------

    // As people and a small model write them.
    private static readonly string[] Everyday =
    [
        "nvm use 22 && npm ci --no-audit --no-fund",
        "rm -rf node_modules package-lock.json && npm install",
        "npm run dev -- --port 4000 --host 0.0.0.0 > /tmp/dev.log 2>&1 &",
        "npx tsc --noEmit && npx eslint \"src/**/*.{ts,tsx}\" --max-warnings 0",
        "npm outdated; npm ls react react-dom",
        "node -e \"const p=require('./package.json'); console.log(p.version, Object.keys(p.dependencies).length)\"",
        "npx create-vite@latest web -- --template react-ts && cd web && npm install",
        "PORT=3001 NODE_ENV=production node dist/server.js",
        "npm version minor --no-git-tag-version && git commit -am \"Bump the version\"",
        "lsof -ti :3000 | xargs -r kill -9; npm start",
        "npx vitest run src/publish.test.ts --reporter=verbose 2>&1 | tail -40",
        "npx prisma migrate dev --name add_users && npx prisma generate",
        "pnpm --filter @shop/api run build && pnpm --filter @shop/web exec vite build",
        "env $(grep -v '^#' .env | xargs) node scripts/seed.js",
        "find . -name node_modules -type d -prune -exec du -sh {} + | sort -h | tail",
        "python3 -m venv .venv && . .venv/bin/activate && pip install -r requirements.txt",
        "source .venv/bin/activate; pytest -x -q tests/test_orders.py::test_total",
        "pip freeze | grep -i django > /tmp/django.txt; diff /tmp/django.txt requirements.txt",
        "python3 - <<'E'\nimport json,sys\nd=json.load(open(\"data.json\"))\nprint(len(d), sorted(d[0]))\nE",
        "uv sync && uv run ruff check --fix . && uv run mypy src",
        "python manage.py makemigrations shop && python manage.py migrate --plan",
        "find . -name '__pycache__' -type d -exec rm -rf {} + ; find . -name '*.pyc' -delete",
        "python3 -m http.server 8000 --directory public &",
        "export PYTHONPATH=\"$PWD/src${PYTHONPATH:+:$PYTHONPATH}\"; python -m app.worker --once",
        "poetry add httpx && poetry run python -c \"import httpx; print(httpx.__version__)\"",
        "jupyter nbconvert --to script notebooks/*.ipynb --output-dir scripts/",
        "rm -rf dist build *.egg-info && python -m build && ls -lh dist",
        "for v in 3.11 3.12 3.13; do uv run --python $v pytest -q || echo \"failed on $v\"; done",
        "kill \"$(cat server.pid)\" && rm -f server.pid && python server.py & echo $! > server.pid",
        "dotnet new webapi -n Shop.Api -o src/Shop.Api && dotnet sln add src/Shop.Api",
        "dotnet test --filter \"FullyQualifiedName~OrderTests\" --logger \"console;verbosity=normal\" | grep -E \"Failed|Passed!\"",
        "dotnet publish src/Shop.Api -c Release -r linux-x64 --self-contained -o out/",
        "find . \\( -name bin -o -name obj \\) -type d -prune -exec rm -rf {} +",
        "dotnet ef migrations add AddOrders -p src/Shop.Data -s src/Shop.Api && dotnet ef database update",
        "dotnet list package --outdated --include-transitive | grep '>'",
        "ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Shop.Api --no-build -- --urls http://localhost:5080",
        "dotnet pack -c Release -o artifacts && dotnet nuget add source \"$PWD/artifacts\" -n local",
        "dotnet user-secrets list --project src/Shop.Api | cut -d= -f1",
        "dotnet format --verify-no-changes || (dotnet format && git diff --stat)",
        "dotnet --list-sdks; cat global.json",
        "go mod tidy && go vet ./... && go test ./... -race -count=1",
        "CGO_ENABLED=0 GOOS=linux go build -ldflags \"-s -w -X main.version=$(git describe --tags --always)\" -o bin/shop ./cmd/shop",
        "go test ./internal/... -run 'TestPublish|TestPush' -v 2>&1 | grep -E '^(---|\\s+---|FAIL|ok)'",
        "go install golang.org/x/tools/gopls@latest && ls \"$(go env GOPATH)/bin\"",
        "gofmt -l . | tee /dev/stderr | wc -l",
        "go test -coverprofile=c.out ./... && go tool cover -func=c.out | tail -1",
        "go run ./cmd/migrate -dsn \"$DATABASE_URL\" up",
        "rm -f bin/shop && make build && ./bin/shop --version",
        "cargo build --release && strip target/release/shop && ls -lh target/release/shop",
        "cargo clippy --all-targets -- -D warnings",
        "cargo test --workspace -- --nocapture push_order",
        "RUST_LOG=debug cargo run --bin worker -- --once --queue mail",
        "cargo add serde --features derive && cargo fmt",
        "rustup update stable && rustc --version",
        "cargo tree -i openssl-sys | head -20; du -sh target",
        "rm -rf target/debug/incremental && cargo check",
        "docker compose up -d --build && docker compose logs -f --tail=50 api",
        "docker build -t shop-api:dev --build-arg VERSION=\"$(cat VERSION)\" .",
        "docker ps -a --filter status=exited -q | xargs -r docker rm",
        "docker compose exec -T db pg_dump -U shop shop | gzip > backup-$(date +%F).sql.gz",
        "docker run --rm -it -v \"$PWD\":/src -w /src node:22 npm test",
        "docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}' | sort -k2 -h | tail -5",
        "docker system prune -af --volumes",
        "docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' shop-api-1",
        "docker compose down -v && rm -rf ./data/postgres",
        "docker cp shop-api-1:/app/logs/error.log ./logs/ && tail -100 logs/error.log",
        "docker save shop-api:dev | gzip > shop-api.tar.gz",
        "until docker compose exec db pg_isready; do sleep 1; done",
        "git fetch --prune && git status -sb && git log --oneline origin/main..HEAD",
        "git switch -c fix/push-notifications && git add -A && git commit -m \"Fix push notifications\"",
        "git stash push -u -m wip && git rebase origin/main && git stash pop",
        "git log -p -S 'publishOrder' -- src/ | head -80",
        "git diff --name-only origin/main... | grep '\\.py$' | xargs -r ruff check",
        "git branch --merged main | grep -vE '^\\*|main' | xargs -r git branch -d",
        "git rev-list --count HEAD; git shortlog -sn | head",
        "git checkout HEAD~1 -- src/config.ts && git diff --cached",
        "git tag -a v1.4.0 -m \"v1.4.0\" && git show v1.4.0 --stat",
        "git clone --depth 1 https://github.com/acme/shop-examples.git /tmp/examples && ls /tmp/examples",
        "git worktree add ../shop-hotfix main && cd ../shop-hotfix && npm ci",
        "git bisect start HEAD v1.2.0 && git bisect run npm test",
        "git remote -v; git config --get remote.origin.url",
        "systemctl status shop-api --no-pager -l; journalctl -u shop-api -n 100 --no-pager",
        "sudo systemctl daemon-reload && sudo systemctl restart shop-api && systemctl is-active shop-api",
        "sudo tee /etc/systemd/system/shop-api.service > /dev/null <<'E'\n[Service]\nExecStart=/usr/bin/node /srv/shop/server.js\nE",
        "journalctl -u nginx --since \"1 hour ago\" -o cat | grep -c ' 502 '",
        "sudo cp deploy/nginx.conf /etc/nginx/conf.d/shop.conf && sudo nginx -t && sudo systemctl reload nginx",
        "systemctl --user list-timers --all; loginctl show-user \"$USER\" -p Linger",
        "find . -type f -size +50M -not -path './.git/*' -exec ls -lh {} \\; | awk '{print $5,$9}'",
        "grep -rln \"TODO\" src | while read -r f; do echo \"$f: $(grep -c TODO \"$f\")\"; done",
        "mkdir -p backup && cp -a config/*.yml backup/ && sed -i 's/debug: true/debug: false/' config/*.yml",
        "tar czf \"../shop-$(date +%Y%m%d).tar.gz\" --exclude=node_modules --exclude=.git .",
        "for f in *.jpeg; do mv -- \"$f\" \"${f%.jpeg}.jpg\"; done",
        "curl -s https://api.example.test/orders?limit=5 | jq -r '.[] | [.id,.total] | @tsv' | column -t",
        "rsync -av --delete dist/ ana@web1:/srv/shop/public/",
        "df -h / /home; du -xh --max-depth=1 ~ 2>/dev/null | sort -h | tail -15",
        "cat access.log | awk '{print $1}' | sort | uniq -c | sort -rn | head",
        "ls -t backups/*.sql.gz | tail -n +8 | xargs -r rm --",
        "chmod +x scripts/*.sh && ./scripts/setup.sh --local",
        "mkdir -p ~/.config/shop && cp config/example.toml ~/.config/shop/config.toml && ${EDITOR:-nano} ~/.config/shop/config.toml",
        "TMP=$(mktemp -d) && unzip -q assets.zip -d \"$TMP\" && cp -r \"$TMP\"/images public/ && rm -rf \"$TMP\"",
    ];

    [Fact]
    public void A_hundred_everyday_commands_do_not_ask()
    {
        var place = new CommandPlace("/work/app", "/work/app", "/home/ana", name => name switch { "USER" => "ana", "CI" => "true", "PATH" => "/usr/local/bin:/usr/bin", _ => null });

        Everyday.Should().HaveCount(100);
        Everyday.Where(command => CommandRules.Of(command, place).Met.Count > 0).Should().BeEmpty();
    }
}
