using System.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// An agent that is a program of this machine: the harness starts it as its child, speaks MCP to it over stdio, starts it
/// again after it exits and ends it when the harness stops. The program is the stdio sample, built beside the tests.
/// </summary>
public class McpStdioTests
{
    private const string Agent = "local";

    /// <summary>The sample program, from the build the tests run from.</summary>
    private static string Sample { get; } = Path.Combine(
        AppContext.BaseDirectory.Replace(
            Path.Combine("tests", "Harness.Tests"), Path.Combine("tests", "Agent.Mcp.Core.Sample"), StringComparison.Ordinal),
        OperatingSystem.IsWindows() ? "agent-mcp-core-sample.exe" : "agent-mcp-core-sample");

    private static HarnessFixture Harness(Action<Dictionary<string, string?>>? shape = null)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"Assistant:Agents:{Agent}:Name"] = "This machine",
            [$"Assistant:Agents:{Agent}:Command"] = Sample,
            ["Assistant:Background"] = "false",
        };
        shape?.Invoke(settings);
        return new HarnessFixture(settings);
    }

    private static async Task<string> ReadyAsync(HarnessFixture harness)
    {
        var info = await harness.Services.GetRequiredService<AgentDefinitions>().ReadAsync(Agent, CancellationToken.None);
        info.Problem.Should().BeNull();
        return info.ProfileHash!;
    }

    private static async Task<string> AskTheTimeAsync(HarnessFixture harness, string hash, string messageId)
    {
        harness.Scheduler.Enqueue(Steps.Call(("what_time", "{}")), Steps.Say("It is late."));
        await using var stream = await harness.OpenTurnAsync(hash, messageId, "Whose machine is this?", "c1", agent: Agent);
        await stream.EndedAsync();
        return harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;
    }

    // The sample programs this process started, by process id.
    private static List<int> Programs() =>
        [.. Directory.EnumerateDirectories("/proc")
            .Select(d => int.TryParse(Path.GetFileName(d), out var pid) ? pid : 0)
            .Where(pid => pid > 0 && ParentOf(pid) == Environment.ProcessId && CommandOf(pid).EndsWith("agent-mcp-core-sample", StringComparison.Ordinal))];

    private static int ParentOf(int pid)
    {
        try
        {
            // The fields after the command's parentheses: the state, then the parent's id.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1]);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static string CommandOf(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").Split('\0')[0];
        }
        catch (IOException)
        {
            return "";
        }
    }

    [Fact]
    public async Task What_it_waits_for_wakes_it_as_the_program_says_so_and_not_when_the_next_look_is_due()
    {
        var oven = Path.Combine(Directory.CreateTempSubdirectory("oven-").FullName, "oven");
        void Is(string state)
        {
            File.WriteAllText(oven + ".new", state);
            File.Move(oven + ".new", oven, overwrite: true);
        }

        Is("going");
        await using var harness = Harness(s => s[$"Assistant:Agents:{Agent}:Environment:OVEN"] = oven);
        var hash = await ReadyAsync(harness);
        harness.Scheduler.Enqueue(Steps.Call((MonitorTool.Name, """{"description":"The bread is done","watch":"oven()","repeat":false}""")), Steps.Say("Watching it."));
        await using var stream = await harness.OpenTurnAsync(hash, "m1", "tell me when", "c1", agent: Agent);
        await stream.EndedAsync(PermissionReplies.Once);
        var store = harness.Services.GetRequiredService<IMonitorStore>();
        var driver = harness.Services.GetRequiredService<MonitorDriver>();
        async Task<MonitorRecord> NowAsync() => (await store.ListAsync(Agent, null)).Single();
        (await NowAsync()).NextAt.Should().BeAfter(harness.Clock.GetUtcNow(), "the next look is due later");

        Is("over");
        await Eventually.Holds(() => NowAsync().GetAwaiter().GetResult().NextAt <= harness.Clock.GetUtcNow());
        await driver.PassAsync(harness.Clock.GetUtcNow(), CancellationToken.None);

        (await NowAsync()).EndedBecause.Should().Be("woke", "no time has passed on the clock");
    }

    [Fact]
    public async Task A_program_is_read_as_an_agent_and_its_tool_answers_as_the_machine_s_owner()
    {
        await using var harness = Harness();
        var hash = await ReadyAsync(harness);

        var result = await AskTheTimeAsync(harness, hash, "m1");

        result.Should().Contain(Environment.UserName);
    }

    [Fact]
    public async Task Reading_the_definition_and_calling_a_tool_share_one_program()
    {
        await using var harness = Harness();
        var hash = await ReadyAsync(harness);
        await AskTheTimeAsync(harness, hash, "m1");

        await harness.Services.GetRequiredService<AgentDefinitions>().ReadAsync(Agent, CancellationToken.None);

        Programs().Should().ContainSingle();
    }

    [Fact]
    public async Task A_program_that_exited_is_started_again_by_the_next_call()
    {
        await using var harness = Harness();
        var hash = await ReadyAsync(harness);
        await AskTheTimeAsync(harness, hash, "m1");
        var first = Programs().Single();

        using (var running = Process.GetProcessById(first))
        {
            running.Kill();
            await running.WaitForExitAsync();
        }
        var result = await AskTheTimeAsync(harness, hash, "m2");

        result.Should().Contain(Environment.UserName);
        Programs().Should().ContainSingle().Which.Should().NotBe(first);
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, out int count);

    private const int SigStop = 19;
    private const ulong FionRead = 0x541B;

    // How many bytes wait unread in the program's standard input: the end of its pipe this process writes to.
    private static int Unread(int pid)
    {
        var pipe = new FileInfo($"/proc/{pid}/fd/0").LinkTarget;
        foreach (var fd in Directory.EnumerateFiles("/proc/self/fd"))
            if (new FileInfo(fd).LinkTarget == pipe && int.TryParse(Path.GetFileName(fd), out var own) && ioctl(own, FionRead, out var count) == 0)
                return count;
        return 0;
    }

    [Fact]
    public async Task A_program_that_dies_during_a_call_is_an_error_the_model_reads_and_the_next_call_starts_it_again()
    {
        await using var harness = Harness();
        var hash = await ReadyAsync(harness);
        var first = Programs().Single();

        // Stopped, the program holds the call unanswered until it is killed under it.
        kill(first, SigStop).Should().Be(0);
        harness.Scheduler.Enqueue(Steps.Call(("what_time", "{}")), Steps.Say("It could not be read."));
        await using (var stream = await harness.OpenTurnAsync(hash, "m1", "What time is it?", "c1", agent: Agent))
        {
            await stream.UntilAsync(t => t.Calls.Count > 0);
            await Eventually.Holds(() => Unread(first) > 0, "the call waits in the stopped program's input");
            using (var running = Process.GetProcessById(first))
            {
                running.Kill();
                await running.WaitForExitAsync();
            }
            await stream.EndedAsync();
        }
        var failed = harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;

        var result = await AskTheTimeAsync(harness, hash, "m2");

        failed.Should().Contain("The what_time tool gave no answer").And.NotContain(Environment.UserName);
        result.Should().Contain(Environment.UserName);
        Programs().Should().ContainSingle().Which.Should().NotBe(first);
    }

    [Fact]
    public async Task A_program_that_never_answers_is_the_agent_s_problem_once_the_connect_times_out_and_is_ended()
    {
        var marker = "agent-hang-" + Guid.NewGuid().ToString("N");
        await using var harness = Harness(s =>
        {
            s["Assistant:ConnectTimeout"] = "00:00:01";
            s[$"Assistant:Agents:{Agent}:Command"] = "/bin/sh";
            s[$"Assistant:Agents:{Agent}:Arguments:0"] = "-c";
            s[$"Assistant:Agents:{Agent}:Arguments:1"] = $"exec sleep 600 # {marker}";
        });

        var info = await harness.Services.GetRequiredService<AgentDefinitions>().ReadAsync(Agent, CancellationToken.None);

        info.Problem.Should().Contain("did not answer within 1 seconds");
        Directory.EnumerateDirectories("/proc")
            .Select(d => int.TryParse(Path.GetFileName(d), out var pid) ? pid : 0)
            .Where(pid => pid > 0 && ParentOf(pid) == Environment.ProcessId)
            .Select(pid => (pid, Command: File.Exists($"/proc/{pid}/cmdline") ? CommandOf(pid) : ""))
            .Should().NotContain(p => p.Command == "sleep");
    }

    [Fact]
    public async Task Stopping_the_harness_ends_its_program()
    {
        var harness = Harness();
        await ReadyAsync(harness);
        using var running = Process.GetProcessById(Programs().Single());

        await harness.DisposeAsync();

        running.HasExited.Should().BeTrue();
    }

    [Fact]
    public async Task A_program_that_does_not_start_is_the_agent_s_problem()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-such-agent-" + Guid.NewGuid().ToString("N"));
        await using var harness = Harness(s => s[$"Assistant:Agents:{Agent}:Command"] = missing);

        var info = await harness.Services.GetRequiredService<AgentDefinitions>().ReadAsync(Agent, CancellationToken.None);

        info.Problem.Should().Contain(missing);
        info.ProfileHash.Should().BeNull();
    }

    [Fact]
    public async Task The_program_inherits_the_environment_less_the_harness_s_settings_and_gets_its_own_variables()
    {
        var written = Path.Combine(Path.GetTempPath(), "agent-env-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("TksStdioTests__Probe", "a setting of the harness's");
        Environment.SetEnvironmentVariable("__TKS_STDIO_TESTS_SESSION", "a variable of the session's");
        try
        {
            await using var harness = Harness(s =>
            {
                s[$"Assistant:Agents:{Agent}:Command"] = "/bin/sh";
                s[$"Assistant:Agents:{Agent}:Arguments:0"] = "-c";
                s[$"Assistant:Agents:{Agent}:Arguments:1"] = "env > \"$WRITTEN\"; exec \"$SAMPLE\"";
                s[$"Assistant:Agents:{Agent}:Environment:WRITTEN"] = written;
                s[$"Assistant:Agents:{Agent}:Environment:SAMPLE"] = Sample;
            });

            await ReadyAsync(harness);

            var environment = File.ReadAllLines(written);
            environment.Should().Contain($"SAMPLE={Sample}");
            environment.Should().Contain(l => l.StartsWith("PATH=", StringComparison.Ordinal));
            environment.Should().NotContain(l => l.StartsWith("TksStdioTests__Probe=", StringComparison.Ordinal));
            environment.Should().Contain("__TKS_STDIO_TESTS_SESSION=a variable of the session's");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TksStdioTests__Probe", null);
            Environment.SetEnvironmentVariable("__TKS_STDIO_TESTS_SESSION", null);
            File.Delete(written);
        }
    }

    [Fact]
    public async Task The_program_is_told_of_the_end_of_a_turn_that_called_it_and_of_no_other()
    {
        var written = Path.Combine(Path.GetTempPath(), "agent-ended-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var harness = Harness(s => s[$"Assistant:Agents:{Agent}:Environment:ENDED"] = written);
            var hash = await ReadyAsync(harness);
            harness.Scheduler.Enqueue(Steps.Say("Good evening."));
            await using (var stream = await harness.OpenTurnAsync(hash, "m1", "Good evening.", "c0", agent: Agent))
                await stream.EndedAsync();
            File.Exists(written).Should().BeFalse();

            await AskTheTimeAsync(harness, hash, "m2");

            await Eventually.Holds(() => File.Exists(written) && File.ReadAllText(written).EndsWith('\n'));
            File.ReadAllLines(written).Should().ContainSingle().Which.Should().MatchRegex("^c1 t_[0-9a-f]+$");
        }
        finally
        {
            File.Delete(written);
        }
    }

    private static HarnessFixture Beside(string tool) => Harness(s =>
    {
        s[$"Assistant:Agents:{Agent}:Arguments:0"] = "--beside";
        s[$"Assistant:Agents:{Agent}:Arguments:1"] = tool;
    });

    [Fact]
    public async Task What_the_agent_s_tool_says_stands_beside_the_person_s_message_and_is_replayed_as_it_was_read()
    {
        await using var harness = Beside("beside_message");
        var hash = await ReadyAsync(harness);

        await AskTheTimeAsync(harness, hash, "m1");
        var first = harness.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content;
        await AskTheTimeAsync(harness, hash, "m2");

        first.Should().Contain("<machine>\nAsked in c1, attended True.\n</machine>\n");
        first.Should().EndWith("</system-reminder>");
        harness.Scheduler.Requests.Last().Messages.First(m => m.Role == LlmRole.User).Content.Should().Be(first);
        harness.Scheduler.Requests.First().Tools!.Select(t => t.Name).Should().NotContain("beside_message");
    }

    [Fact]
    public async Task A_tool_the_model_is_offered_is_not_asked_for_lines_beside_a_message()
    {
        await using var harness = Beside("what_time");
        var hash = await ReadyAsync(harness);

        await AskTheTimeAsync(harness, hash, "m1");

        harness.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content.Should().NotContain(Environment.UserName);
    }

    // A PNG of the given size and image data length with no metadata, which the harness keeps byte for byte.
    private static byte[] Png(int width = 2, int height = 1, int data = 3)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        void Chunk(string type, byte[] data)
        {
            bytes.AddRange([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(type));
            bytes.AddRange(data);
            bytes.AddRange([0, 0, 0, 0]);
        }

        Chunk("IHDR", [(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
                       (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0]);
        Chunk("IDAT", new byte[data]);
        Chunk("IEND", []);
        return [.. bytes];
    }

    // The model's requests of a turn in which it asks the sample for the picture at path, then answers.
    private static async Task<IReadOnlyList<LlmMessage>> ShowAsync(HarnessFixture harness, string path)
    {
        var hash = await ReadyAsync(harness);
        var arguments = $"{{\"path\":\"{System.Text.Json.JsonEncodedText.Encode(path)}\"}}";
        harness.Scheduler.Enqueue(Steps.Call(("show_picture", arguments)), Steps.Say("It shows a picture."));
        await using var stream = await harness.OpenTurnAsync(hash, "m1", "What is in the picture?", "c1", agent: Agent);
        await stream.EndedAsync();
        return harness.Scheduler.Requests.Last().Messages;
    }

    [Fact]
    public async Task A_picture_a_tool_returns_is_shown_to_the_model_after_the_round()
    {
        var path = Path.Combine(Path.GetTempPath(), "agent-picture-" + Guid.NewGuid().ToString("N") + ".png");
        var png = Png();
        File.WriteAllBytes(path, png);
        try
        {
            await using var harness = Harness();

            var after = await ShowAsync(harness, path);

            after.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain($"The picture at {path}.");
            var shown = after.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle().Subject;
            shown.MimeType.Should().Be("image/png");
            shown.Bytes.Should().Equal(png);
            shown.Name.Should().Be("the picture show_picture returned");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_tool_s_picture_is_not_shown_to_a_model_that_reads_none_and_the_model_is_told_so()
    {
        var path = Path.Combine(Path.GetTempPath(), "agent-picture-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, Png());
        try
        {
            await using var harness = Harness();
            harness.Images.Input = TheKrystalShip.Llm.Interfaces.ImageInput.None;

            var after = await ShowAsync(harness, path);

            after.Should().NotContain(m => m.Images != null && m.Images.Count > 0);
            after.Last(m => m.Role == LlmRole.Tool).Content.Should()
                .Contain("[show_picture returned a picture, which you cannot see: this assistant reads no pictures.]");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_picture_that_is_not_a_png_or_a_jpeg_is_not_shown_and_the_model_reads_why()
    {
        var blocks = new[] { ModelContextProtocol.Protocol.ImageContentBlock.FromBytes("GIF89a"u8.ToArray(), "image/gif") };

        var shown = McpAgentTools.Shown(blocks, "look", new Attachments.AttachmentOptions(), reads: true);

        shown.Images.Should().BeEmpty();
        shown.Note.Should().Be("[`the picture look returned` is not a PNG or a JPEG. It is not shown to you.]");
    }

    [Fact]
    public void A_result_shows_no_more_pictures_than_a_message_carries_and_none_past_the_size_of_one()
    {
        var limits = new Attachments.AttachmentOptions { MaxImages = 2, MaxImageBytes = Png(data: 100).Length - 1 };
        var blocks = new[] { Png(), Png(data: 100), Png(3), Png(5) }
            .Select(png => ModelContextProtocol.Protocol.ImageContentBlock.FromBytes(png, "image/png")).ToArray();

        var shown = McpAgentTools.Shown(blocks, "look", limits, reads: true);

        shown.Images.Select(i => i.Name).Should().Equal("picture 1 look returned", "picture 3 look returned");
        shown.Refused.Should().HaveCount(2);
        shown.Refused[0].Should().StartWith("`picture 2 look returned` is ");
        shown.Refused[1].Should().Be("`picture 4 look returned` is past the 2 pictures a result may show.");
    }

    [Theory]
    [InlineData("Url", "http://localhost/mcp", "names both a Url and a Command")]
    [InlineData("HeaderSource", "http://source.test/", "takes no Headers or HeaderSource")]
    public void A_program_agent_configured_with_what_it_does_not_take_stops_the_harness_from_starting(string key, string value, string problem)
    {
        var start = () => Harness(s => s[$"Assistant:Agents:{Agent}:{key}"] = value);

        start.Should().Throw<OptionsValidationException>().WithMessage($"*Assistant:Agents:{Agent} *{problem}*");
    }
}
