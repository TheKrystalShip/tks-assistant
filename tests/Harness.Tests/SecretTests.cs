using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The values a host with a shell hides: replaced where the text comes in, so that nothing the model reads, no frame, no record
/// and no file of the harness holds one, whichever way it was cut on its way in; and a mark is never written back in its place.
/// Every value here is invented.
/// </summary>
public class SecretTests
{
    private const string Una = "user-1";
    private const string Key = "invented-key-4f9a2c7d1e";
    private const string Mark = "[secret SHOP_KEY]";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static string Project(params (string Path, string Text)[] files)
    {
        var project = Directory.CreateTempSubdirectory("secret-tests-").FullName;
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project, path))!);
            File.WriteAllText(Path.Combine(project, path), text);
        }

        return project;
    }

    private static Dictionary<string, string?> Settings(string project, params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Harness:Shell:Enabled"] = "true",
            ["Harness:Shell:Ask"] = "none",
            ["Harness:Shell:Directory"] = project,
        };
        foreach (var (key, value) in more)
            settings[key] = value;
        return settings;
    }

    private static string Args(string command, string more = "") =>
        $$"""{"command":{{System.Text.Json.JsonSerializer.Serialize(command, ShellTestJson.Default.String)}}{{more}}}""";

    private static async Task<List<Frame>> TurnAsync(HarnessFixture fx, string hash, params (string Tool, string Arguments)[] calls)
    {
        fx.Scheduler.Enqueue([.. calls.Select(c => Steps.Call(c)), Steps.Say("Done.")]);
        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m" + Guid.NewGuid().ToString("N"));
        return await stream.ReadToEndAsync();
    }

    private static List<string> Results(IEnumerable<Frame> frames) =>
        [.. frames.Where(f => f.Type is FrameTypes.ToolSuccess or FrameTypes.ToolFailed).Select(f => f.Str("text")!)];

    // Everything that left the harness or stayed in it: the frames, what the model was asked, and every file of its state.
    private static void HoldsNowhere(string value, HarnessFixture fx, IEnumerable<Frame> frames)
    {
        frames.Should().NotContain(f => f.Data.GetRawText().Contains(value));
        fx.Scheduler.Requests.SelectMany(r => r.Messages).Should().NotContain(m => m.Content.Contains(value));
        Directory.EnumerateFiles(fx.Root, "*", SearchOption.AllDirectories)
            .Where(f => ReadShared(f).AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0).Should().BeEmpty();
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    // ---- a value in a text --------------------------------------------------------------------

    [Fact]
    public void A_value_is_marked_by_its_name_the_longest_first_and_a_short_one_is_left()
    {
        var secrets = new SecretSet([("SHOP_KEY", Key), ("LONGER", Key + "-and-more"), ("SAME", Key), ("DEBUG", "true"), ("PORT", "5432")]);

        secrets.Hide($"{Key} {Key}-and-more {Key[..^1]} true 5432")
            .Should().Be($"{Mark} [secret LONGER] {Key[..^1]} true 5432");
    }

    [Fact]
    public void A_key_of_several_lines_is_hidden_line_by_line_and_what_opens_and_closes_it_is_left()
    {
        var secrets = new SecretSet([("CERT", "-----BEGIN KEY-----\nAAAAinvented01\nBBBBinvented02\n-----END KEY-----")]);

        secrets.Hide("2: AAAAinvented01\n-----BEGIN KEY-----\nBBBBinvented02").Should().Be("2: [secret CERT]\n-----BEGIN KEY-----\n[secret CERT]");
    }

    [Fact]
    public void Wherever_a_text_is_cut_into_pieces_its_values_are_hidden_as_in_the_whole()
    {
        var secrets = new SecretSet([("SHOP_KEY", Key), ("LONGER", Key + "-and-more"), ("ACCENTED", "contraseña-inventada-ñ")]);
        var text = Encoding.UTF8.GetBytes($"in{Key}inv {Key}-and-more contraseña-inventada-ñ {Key}-and-");
        var whole = secrets.Hide(Encoding.UTF8.GetString(text));
        whole.Should().Be($"in{Mark}inv [secret LONGER] [secret ACCENTED] {Mark}-and-");

        for (var cut = 0; cut <= text.Length; cut++)
            In(text[..cut], text[cut..]).Should().Be(whole, "cut at {0}", cut);
        In([.. text.Select(b => new[] { b })]).Should().Be(whole, "a byte at a time");

        string In(params byte[][] pieces)
        {
            var stream = new SecretStream(() => secrets);
            return Encoding.UTF8.GetString([.. pieces.SelectMany(p => stream.Take(p)), .. stream.End()]);
        }
    }

    [Fact]
    public void Only_what_may_be_the_start_of_a_value_waits_and_the_end_gives_it_or_hides_a_value_cut_short()
    {
        var secrets = new SecretSet([("SHOP_KEY", Key)]);
        string Shown(string piece, out string end)
        {
            var stream = new SecretStream(() => secrets);
            var shown = Encoding.UTF8.GetString(stream.Take(Encoding.UTF8.GetBytes(piece)));
            end = Encoding.UTF8.GetString(stream.End());
            return shown;
        }

        Shown("listening on 3000", out var end).Should().Be("listening on 3000");
        end.Should().BeEmpty();
        Shown("listening in", out end).Should().Be("listening ");
        end.Should().Be("in");
        Shown("it is " + Key[..^3], out end).Should().Be("it is ");
        end.Should().Be(Mark);
    }

    // ---- a project's .env ---------------------------------------------------------------------

    [Theory]
    [InlineData("SHOP_KEY=invented-1234", "SHOP_KEY", "invented-1234")]
    [InlineData("  export SHOP_KEY = invented-1234  # the test one", "SHOP_KEY", "invented-1234")]
    [InlineData("SHOP_KEY='invented 1234 # kept'", "SHOP_KEY", "invented 1234 # kept")]
    [InlineData("SHOP_KEY=\"invented\\n\\\"1234\\\"\"", "SHOP_KEY", "invented\n\"1234\"")]
    [InlineData("SHOP_KEY=\"first line\nsecond line\"\nOTHER=x", "SHOP_KEY", "first line\nsecond line")]
    [InlineData("SHOP_KEY=invented#1234", "SHOP_KEY", "invented#1234")]
    [InlineData("#SHOP_KEY=invented-old-1234", "SHOP_KEY", "invented-old-1234")]
    [InlineData("SHOP_KEY=\"never closed", "SHOP_KEY", "\"never closed")]
    public void A_variable_is_read_as_a_program_that_loads_the_file_reads_it(string text, string name, string value)
    {
        var read = EnvFile.Read("\n# a remark\n" + text.Replace("\n", "\r\n", StringComparison.Ordinal));

        read[0].Should().Match<EnvVariable>(v => v.Name == name && v.Value == value);
    }

    [Fact]
    public void What_is_no_assignment_sets_nothing()
    {
        EnvFile.Read("# KEY = is what the shop calls it\nnot a line\n=x\n1A=b\nEMPTY=\n").Should().BeEmpty();
    }

    [Fact]
    public void The_files_of_a_project_are_found_in_its_folders_and_not_in_what_it_installed_nor_past_a_link()
    {
        var outside = Project((".env", "A=b"));
        var project = Project((".env", ""), ("web/.env.local", ""), ("web/deep/staging.env", ""), ("node_modules/x/.env", ""), (".env.example", ""), ("env.md", ""));
        Directory.CreateSymbolicLink(Path.Combine(project, "linked"), outside);

        EnvFile.Under(project, 100, out var whole).Select(f => Path.GetRelativePath(project, f))
            .Should().Equal(".env", ".env.example", "web/.env.local", "web/deep/staging.env");
        whole.Should().BeTrue();
        EnvFile.Under(project, 1, out whole).Should().HaveCount(2);
        whole.Should().BeFalse();
    }

    // ---- what a command prints ----------------------------------------------------------------

    [Fact]
    public async Task A_command_that_prints_the_file_shows_the_mark_to_everyone_and_leaves_the_value_nowhere()
    {
        var project = Project((".env", $"DATABASE=shop\nSHOP_KEY={Key}\nPORT=5432\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, (ShellTool.Name, Args("cat .env")));

        Results(frames).Single().Should().Contain($"DATABASE=shop\nSHOP_KEY={Mark}\nPORT=5432\n").And.EndWith("Exit code: 0");
        HoldsNowhere(Key, fx, frames);
        (await File.ReadAllTextAsync(Path.Combine(project, ".env"))).Should().Contain(Key, "the file itself is as it was");
    }

    [Fact]
    public async Task A_value_that_comes_in_two_pieces_is_in_neither_the_line_shown_meanwhile_nor_the_file_nor_the_result()
    {
        var project = Project((".env", $"SHOP_KEY={Key}\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call((ShellTool.Name, Args(
                $"printf 'the key is {Key[..9]}'; until [ -e first ]; do sleep 0.01; done; printf '{Key[9..]} '; until [ -e second ]; do sleep 0.01; done; echo end"))),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (first, before) = await stream.UntilAsync(FrameTypes.ToolProgress);
        first.Str("text").Should().Be("the key is");
        var output = Directory.EnumerateFiles(fx.Root, "sh_*.log", SearchOption.AllDirectories).Single();
        Encoding.UTF8.GetString(ReadShared(output)).Should().Be("the key is ", "the start of a value waits for the rest");
        await File.WriteAllTextAsync(Path.Combine(project, "first"), "");
        await Eventually.Holds(() => Encoding.UTF8.GetString(ReadShared(output)) == $"the key is {Mark} ", "the rest has come");
        await File.WriteAllTextAsync(Path.Combine(project, "second"), "");

        List<Frame> frames = [.. before, first, .. await stream.ReadToEndAsync()];
        Results(frames).Single().Should().Contain($"the key is {Mark} end\n");
        HoldsNowhere(Key, fx, frames);
    }

    [Theory]
    [InlineData("echo done; printf %s KEY", "done\n[secret SHOP_KEY]\n")]
    [InlineData("echo done; printf %s CUT", "done\n[secret SHOP_KEY]\n")]
    [InlineData("echo done; printf %s inven", "done\ninven\n")]
    public async Task The_end_of_a_command_in_the_background_is_told_whole_with_the_value_hidden(string command, string shown)
    {
        var project = Project((".env", $"SHOP_KEY={Key}\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        command = command.Replace("KEY", Key, StringComparison.Ordinal).Replace("CUT", Key[..^2], StringComparison.Ordinal);

        // The command holds the value itself, as one the person wrote does, so only what it printed is looked at.
        await TurnAsync(fx, hash, (ShellTool.Name, Args(command, ",\"background\":true")));
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        await Eventually.Holds(() => harness.InboxOf("kgsm", Una, "c1").Inputs.Count == 1, "the end is told");

        var told = harness.InboxOf("kgsm", Una, "c1").Inputs.Single();
        told.Text.Should().Contain(shown);
        told.Source!.Reports!.Single().Text.Should().Contain(shown);
        var output = Directory.EnumerateFiles(fx.Root, "sh_*.log", SearchOption.AllDirectories).Single();
        Encoding.UTF8.GetString(ReadShared(output)).Should().Be(shown.TrimEnd('\n'));
    }

    [Fact]
    public async Task A_value_with_a_colour_inside_it_is_hidden_from_what_is_read()
    {
        var project = Project((".env", $"SHOP_KEY={Key}\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, (ShellTool.Name, Args("grep --color=always invented .env")));
        var output = Directory.EnumerateFiles(fx.Root, "sh_*.log", SearchOption.AllDirectories).Single();
        var read = await TurnAsync(fx, hash, ("read", $$"""{"path":"{{output}}"}"""));

        Results(frames).Single().Should().Contain($"SHOP_KEY={Mark}");
        Results(read).Single().Should().Contain($"1: SHOP_KEY={Mark}");
    }

    [Fact]
    public async Task A_value_the_command_itself_wrote_into_the_project_is_hidden_from_its_own_result()
    {
        var project = Project();
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, (ShellTool.Name, Args("printf 'SHOP_KEY=invented-%s\\n' 77aa88bb99 | tee .env")));

        Results(frames).Single().Should().Contain($"SHOP_KEY={Mark}").And.NotContain("invented-77aa88bb99");
    }

    // ---- what read and grep give --------------------------------------------------------------

    [Fact]
    public async Task Read_and_grep_mark_a_value_in_a_file_even_where_a_long_line_is_cut_within_it()
    {
        var project = Project((".env", $"SHOP_KEY={Key}\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        // The longest line a page shows ends in the middle of the value, and so does the part grep shows around a match.
        var page = new string('x', TheKrystalShip.Llm.Files.FileShape.PageChars - 9) + Key;
        var around = "match" + new string('y', TheKrystalShip.Llm.Files.FileShape.GrepLineChars - 14) + Key + new string('y', 50);
        using var client = fx.Client();
        var response = await client.PostAsync("/people/user-1/attachments?name=notes.txt", new ByteArrayContent(Encoding.UTF8.GetBytes($"{page}\n{around}\nplain {Key}\n")));
        var file = (await response.Content.ReadFromJsonAsync(Json.AttachmentInfo))!;
        fx.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/conversation/attachments/notes.txt","limit":1}""")),
            Steps.Call(("grep", """{"pattern":"match|plain","path":"/conversation/attachments"}""")),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [file.Id]);
        var results = Results(await stream.ReadToEndAsync());

        results.Should().HaveCount(2);
        results.Where(r => r.Contains(Key[..8], StringComparison.Ordinal)).Should().BeEmpty();
        results[0].Should().Contain("xxx[secret ");
        results[1].Should().Contain($"plain {Mark}");
    }

    // ---- which values -------------------------------------------------------------------------

    [Fact]
    public async Task The_harness_s_own_keys_and_the_variables_an_operator_names_are_hidden()
    {
        Environment.SetEnvironmentVariable("SECRET_TESTS_NAMED", "invented-by-operator-01");
        await using var fx = new HarnessFixture(Settings(
            Project(),
            ("Llm:LlamaCpp:ApiKey", "invented-model-key-02"),
            ("WebSearch:Providers:0:Kind", "Tavily"), ("WebSearch:Providers:0:ApiKey", "invented-search-key-03"),
            ("WebSearch:Providers:1:Kind", "Searxng"), ("WebSearch:Providers:1:Token", "invented-search-token-04"),
            ("Assistant:Agents:movies:Url", "http://localhost:9/mcp"), ("Assistant:Agents:movies:Headers:Authorization", "Bearer invented-agent-key-05"),
            ("Harness:Shell:Secrets:0", "SECRET_TESTS_NAMED")));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var frames = await TurnAsync(fx, hash, (ShellTool.Name, Args(
            "printf 'invented-%s\\n' model-key-02 search-key-03 search-token-04 agent-key-05; echo $SECRET_TESTS_NAMED")));

        Results(frames).Single().Should().Contain(
            "\n[secret Llm__LlamaCpp__ApiKey]\n[secret WebSearch__Providers__0__ApiKey]\n[secret WebSearch__Providers__1__Token]\n"
            + "[secret Assistant__Agents__movies__Headers__Authorization]\n[secret SECRET_TESTS_NAMED]\n");
    }

    // A setting that holds a key and is not listed among the harness's own would be printed as it is, and nothing would say so.
    [Fact]
    public void Every_setting_that_is_a_key_by_its_name_is_among_those_hidden()
    {
        var assemblies = new[] { typeof(LlamaCppOptions).Assembly, typeof(HarnessOptions).Assembly, typeof(AssistantOptions).Assembly };
        var keys = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t.Name.EndsWith("Options", StringComparison.Ordinal))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string)).Select(p => $"{t.Name}.{p.Name}"))
            .Where(n => new[] { "Key", "Token", "Secret", "Password" }.Any(w => n.EndsWith(w, StringComparison.Ordinal)));

        keys.Should().BeEquivalentTo(
            $"{nameof(LlamaCppOptions)}.{nameof(LlamaCppOptions.ApiKey)}",
            $"{nameof(SearchProviderOptions)}.{nameof(SearchProviderOptions.ApiKey)}",
            $"{nameof(SearchProviderOptions)}.{nameof(SearchProviderOptions.Token)}");
    }

    [Fact]
    public async Task An_ordinary_word_is_no_secret_and_a_longer_value_that_holds_one_is()
    {
        string[] words = ["localhost", "127.0.0.1", "development", "production", "postgres", "postgresql", "information"];
        ShellSecrets.Ordinary.Should().BeEquivalentTo(words);
        var project = Project((".env", string.Concat(words.Select((w, i) => $"W{i}={w}\n")) + "UPPER=Production\nLONGER=production-invented-3\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("cat .env")))).Single()
            .Should().Contain(string.Concat(words.Select((w, i) => $"W{i}={w}\n")) + "UPPER=Production\nLONGER=[secret LONGER]\n");
    }

    private const string Region = "eu-west-invented";
    private const string EnvWithRegion = $"REGION={Region}\nSHOP_KEY={Key}\n";
    private const string ExampleWithRegion = "REGION=eu-west-invented\nSHOP_KEY=your-key-here\n";

    // What a command that prints the project's .env file shows.
    private static async Task<string> EnvAsReadAsync(string project)
    {
        await using var fx = new HarnessFixture(Settings(project));
        return Results(await TurnAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), (ShellTool.Name, Args("cat .env")))).Single();
    }

    [Theory]
    [InlineData("")]
    [InlineData("shop")]
    public async Task What_the_last_commit_s_example_shows_under_the_same_name_is_no_secret(string folder)
    {
        var project = Project((Path.Combine(folder, ".env.example"), ExampleWithRegion), (Path.Combine(folder, ".env"), $"{EnvWithRegion}OTHER={Region}-2\n"));
        Commit(project, Path.Combine(folder, ".env.example"));

        // A project may be one folder of a larger repository.
        (await EnvAsReadAsync(Path.Combine(project, folder))).Should().Contain($"REGION={Region}\nSHOP_KEY={Mark}\nOTHER=[secret OTHER]\n");
    }

    [Fact]
    public async Task An_example_made_from_the_env_file_shows_no_key()
    {
        var project = Project((".env.example", ExampleWithRegion), (".env", EnvWithRegion));
        Commit(project, ".env.example");
        await using (var fx = new HarnessFixture(Settings(project)))
        {
            Results(await TurnAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), (ShellTool.Name, Args("cp .env .env.example; cat .env.example")))).Single()
                .Should().Contain($"REGION={Region}\nSHOP_KEY={Mark}\n");
        }

        // A harness that starts with the copy lying there.
        (await EnvAsReadAsync(project)).Should().Contain($"REGION={Region}\nSHOP_KEY={Mark}\n");
    }

    [Theory]
    [InlineData("no repository")]
    [InlineData("no commit")]
    [InlineData("not in the commit")]
    public async Task An_example_no_commit_holds_exempts_nothing(string which)
    {
        var project = Project((".env.example", ExampleWithRegion), (".env", EnvWithRegion), ("notes.txt", "notes\n"));
        if (which == "no commit")
            Git(project, "init", "-q");
        else if (which == "not in the commit")
            Commit(project, "notes.txt");

        (await EnvAsReadAsync(project)).Should().Contain($"REGION=[secret REGION]\nSHOP_KEY={Mark}\n");
    }

    [Fact]
    public async Task A_value_that_was_hidden_stays_hidden_whatever_the_example_or_the_file_says_later()
    {
        var project = Project((".env", $"SHOP_KEY={Key}\n"), ("copy.txt", $"{Key}\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("cat copy.txt")))).Single().Should().Contain(Mark);

        File.Copy(Path.Combine(project, ".env"), Path.Combine(project, ".env.example"));
        Commit(project, ".env.example");
        await File.WriteAllTextAsync(Path.Combine(project, ".env"), $"SHOP_KEY={Key}\nPORT=5433\n");
        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("cat copy.txt")))).Single().Should().Contain(Mark);

        await File.WriteAllTextAsync(Path.Combine(project, ".env"), $"STORE_KEY={Key}\n");
        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("cat copy.txt")))).Single()
            .Should().Contain("[secret STORE_KEY]", "the name that gives the value now is the one a command can use");

        File.Delete(Path.Combine(project, ".env"));
        var gone = await TurnAsync(fx, hash, (ShellTool.Name, Args("cat copy.txt")), (ShellTool.Name, Args($"echo {Mark}")));
        Results(gone)[0].Should().Contain(Mark);
        Results(gone)[1].Should().Contain("Nothing sets SHOP_KEY now, so no command is given it.").And.NotContain("$SHOP_KEY");
        HoldsNowhere(Key, fx, gone);
    }

    [Fact]
    public void Reading_a_commit_runs_nothing_the_repository_s_settings_name()
    {
        var project = Project((".env.example", ExampleWithRegion));
        Commit(project, ".env.example");
        GitHead.Text(Path.Combine(project, ".env.example"), 1000, TimeSpan.FromMinutes(1)).Should().Be(ExampleWithRegion);
        GitHead.Text(Path.Combine(project, ".env.example"), 10, TimeSpan.FromMinutes(1)).Should().BeNull("it is longer");

        // The file's object is missing and promised by a remote that is reached with a command of the repository's own.
        var id = Git(project, "rev-parse", "HEAD:.env.example").Trim();
        File.Delete(Path.Combine(project, ".git", "objects", id[..2], id[2..]));
        var ran = Path.Combine(project, "ran");
        foreach (var (key, value) in new[]
        {
            ("core.repositoryFormatVersion", "1"), ("extensions.partialClone", "origin"), ("remote.origin.promisor", "true"),
            ("remote.origin.url", "ssh://nowhere.invalid/x"), ("core.sshCommand", $"touch '{ran}'; false"),
            ("protocol.allow", "always"), ("protocol.ssh.allow", "always"),
        })
            Git(project, "config", key, value);

        GitHead.Text(Path.Combine(project, ".env.example"), 1000, TimeSpan.FromMinutes(1)).Should().BeNull();
        File.Exists(ran).Should().BeFalse();
    }

    private static void Commit(string project, string file)
    {
        Git(project, "init", "-q");
        Git(project, "add", "-f", file);
        Git(project, "-c", "user.name=Dev", "-c", "user.email=dev@example.invalid", "commit", "-q", "-m", "one");
    }

    private static string Git(string project, params string[] arguments)
    {
        var start = new ProcessStartInfo("git", arguments) { WorkingDirectory = project, RedirectStandardOutput = true };
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        using var git = Process.Start(start)!;
        var said = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        git.ExitCode.Should().Be(0, string.Join(' ', arguments));
        return said;
    }

    [Fact]
    public async Task A_host_without_a_shell_hides_nothing_and_refuses_no_mark()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Llm:LlamaCpp:ApiKey"] = Key });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        var response = await client.PostAsync("/people/user-1/attachments?name=notes.txt", new ByteArrayContent(Encoding.UTF8.GetBytes($"{Key}\n")));
        var file = (await response.Content.ReadFromJsonAsync(Json.AttachmentInfo))!;
        fx.Scheduler.Enqueue(Steps.Call(("read", """{"path":"/conversation/attachments/notes.txt"}""")), Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [file.Id]);

        Results(await stream.ReadToEndAsync()).Single().Should().Contain($"1: {Key}");
    }

    // ---- the mark ------------------------------------------------------------------------------

    [Fact]
    public async Task A_command_that_holds_a_mark_is_not_run_and_reads_which_variable_to_use()
    {
        var project = Project((".env", $"SHOP_KEY={Key}\nPORT=5432\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var refused = (await TurnAsync(fx, hash, (ShellTool.Name, Args($"echo 'SHOP_KEY={Mark}' > .env")))).Single(f => f.Type == FrameTypes.ToolFailed);

        refused.Data.GetProperty("refused").GetBoolean().Should().BeTrue();
        refused.Str("outcome").Should().Be("it holds a hidden value");
        refused.Str("text").Should().Contain($"Nothing was run: {Mark} stands for a hidden value").And.Contain("Write \"$SHOP_KEY\" in its place");
        (await File.ReadAllTextAsync(Path.Combine(project, ".env"))).Should().Contain(Key);
    }

    [Fact]
    public async Task A_mark_of_the_harness_s_own_key_names_no_variable_since_no_command_has_it()
    {
        await using var fx = new HarnessFixture(Settings(Project(), ("Llm:LlamaCpp:ApiKey", Key)));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("echo [secret Llm__LlamaCpp__ApiKey]")))).Single()
            .Should().Contain("It is a key of the assistant's own, which no command is given.").And.NotContain("$Llm");
    }

    [Fact]
    public async Task The_variable_holds_the_value_in_the_command_that_names_it_and_in_no_other()
    {
        var project = Project((".env", $"SHOP_KEY=\"{Key}\"\n#SHOP_KEY=invented-one-of-before\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var results = Results(await TurnAsync(
            fx, hash, (ShellTool.Name, Args("printf %s \"$SHOP_KEY\" | wc -c")), (ShellTool.Name, Args("env | grep -c ^SHOP_"))));

        results[0].Should().Contain($"\n{Key.Length}\n");
        results[1].Should().Contain("\n0\n", "a command that does not name it runs as it would without the file");
    }

    [Fact]
    public async Task Of_two_files_that_differ_the_nearest_above_the_command_gives_the_value_and_neither_beside_it()
    {
        var project = Project((".env", "SHOP_KEY=invented-of-the-root\n"), ("web/.env", "SHOP_KEY=invented-of-the-web-site\n"), ("a/.env.b", "TWICE=invented-1\n"), ("a/.env.c", "TWICE=invented-02\n"));
        await using var fx = new HarnessFixture(Settings(project));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var results = Results(await TurnAsync(
            fx, hash,
            (ShellTool.Name, Args("printf %s \"$SHOP_KEY\" | wc -c")),
            (ShellTool.Name, Args("cd web")),
            (ShellTool.Name, Args("printf %s \"$SHOP_KEY\" | wc -c")),
            (ShellTool.Name, Args("cd ../a; printf %s \"$TWICE\" | wc -c"))));

        results[0].Should().Contain($"\n{"invented-of-the-root".Length}\n");
        results[2].Should().Contain($"\n{"invented-of-the-web-site".Length}\n");
        results[3].Should().Contain("\n0\n", "which one was meant is not known");
        Results(await TurnAsync(fx, hash, (ShellTool.Name, Args("echo [secret TWICE]")))).Single().Should().Contain("More than one file gives TWICE, so load the one you mean first");
    }

    [Theory]
    [InlineData("write", """{"path":"/notebook/new.md","content":"key: [secret SHOP_KEY]\n"}""")]
    [InlineData("edit", """{"path":"/notebook/pancakes.md","old_string":"eggs 2","new_string":"eggs [secret SHOP_KEY]"}""")]
    public async Task Write_and_edit_refuse_a_mark_and_ask_nobody(string tool, string arguments)
    {
        await using var world = new McpWorld(settings: Settings(Project((".env", $"SHOP_KEY={Key}\n"))));
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call((tool, arguments)), Steps.Say("Left it."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == FrameTypes.PermissionAsked);
        var refused = frames.Single(f => f.Type == FrameTypes.ToolFailed);
        refused.Str("text").Should().Contain($"Nothing was written: {Mark} stands for a hidden value");
        refused.Data.GetProperty("refused").GetBoolean().Should().BeTrue();
        world.Tap.Bodies.Should().NotContain(b => b.Contains("files_write"));
    }

    [Fact]
    public async Task An_edit_beside_a_hidden_value_shows_the_mark_and_writes_and_undoes_the_file_s_own_text()
    {
        await using var world = new McpWorld(settings: Settings(Project((".env", "MILK=milk 300 ml\n"))));
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("edit", """{"path":"/notebook/pancakes.md","old_string":"eggs 2","new_string":"eggs 3"}""")), Steps.Say("Three eggs."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var request = asked.Data.GetProperty("request");
        request.GetProperty("edits")[0].GetProperty("after").GetString().Should().Be("# Pancakes\nflour 200 g\n[secret MILK]\neggs 3\n");
        using var client = world.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, before.First().Str("turnId")!, request.GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = PermissionReplies.Once }, Json.PermissionReplyPost)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Data.GetRawText().Contains("milk 300 ml"));
        world.Recipes.Notebook()["pancakes.md"].Text.Should().Be("# Pancakes\nflour 200 g\nmilk 300 ml\neggs 3\n");
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), Json.HeldChanges))!.Changes.Single();
        await client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(McpWorld.Subject, held.ConversationId, held.Confirmation.Handle),
            new ConfirmationOutcomePost { Decision = ConfirmationDecisions.Undo }, Json.ConfirmationOutcomePost);
        world.Recipes.Notebook()["pancakes.md"].Text.Should().Be("# Pancakes\nflour 200 g\nmilk 300 ml\neggs 2\n");
    }
}
