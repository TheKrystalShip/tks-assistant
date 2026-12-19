using System.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Assistant;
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
        await stream.ReadToEndAsync();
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
            await stream.UntilAsync("tool.started");
            await Eventually.Holds(() => Unread(first) > 0, "the call waits in the stopped program's input");
            using (var running = Process.GetProcessById(first))
            {
                running.Kill();
                await running.WaitForExitAsync();
            }
            await stream.ReadToEndAsync();
        }
        var failed = harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;

        var result = await AskTheTimeAsync(harness, hash, "m2");

        failed.Should().Contain("The what_time tool could not be reached").And.NotContain(Environment.UserName);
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

    [Theory]
    [InlineData("Url", "http://localhost/mcp", "names both a Url and a Command")]
    [InlineData("HeaderSource", "http://source.test/", "takes no Headers or HeaderSource")]
    public void A_program_agent_configured_with_what_it_does_not_take_stops_the_harness_from_starting(string key, string value, string problem)
    {
        var start = () => Harness(s => s[$"Assistant:Agents:{Agent}:{key}"] = value);

        start.Should().Throw<OptionsValidationException>().WithMessage($"*Assistant:Agents:{Agent} *{problem}*");
    }
}
