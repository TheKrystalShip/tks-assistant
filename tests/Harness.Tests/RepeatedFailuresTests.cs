using System.Text.Json;

using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

public class RepeatedFailuresTests
{
    private static LlmToolCall Call(string tool, string arguments = "{}") =>
        new(new Tool(tool), JsonDocument.Parse(arguments).RootElement.Clone());

    private static Func<Task<ToolOutput>> Fails(string text, Action? ran = null) => () =>
    {
        ran?.Invoke();
        return Task.FromResult(ToolOutput.Failure(text));
    };

    [Fact]
    public async Task A_first_failure_is_the_tools_own_and_carries_no_note()
    {
        var failures = new RepeatedFailures();

        var output = await failures.RunAsync(Call("draft_game"), Fails("bad name"));

        output.IsError.Should().BeTrue();
        output.Summary.Should().Be("Error: bad name");
    }

    [Fact]
    public async Task The_second_failure_of_a_tool_keeps_its_error_and_adds_the_note_below_it()
    {
        var failures = new RepeatedFailures();
        await failures.RunAsync(Call("draft_game", """{"a":1}"""), Fails("bad name"));

        var output = await failures.RunAsync(Call("draft_game", """{"a":2}"""), Fails("bad port"));

        output.Summary.Should().StartWith("Error: bad port\n\n");
        output.Summary.Should().EndWith(RepeatedFailures.SecondFailure("draft_game"));
        output.Summary.Should().Contain("second failure of draft_game").And.Contain("Do not say it was made.");
    }

    [Fact]
    public async Task The_note_is_per_tool()
    {
        var failures = new RepeatedFailures();
        await failures.RunAsync(Call("draft_game"), Fails("x"));

        var output = await failures.RunAsync(Call("other_tool"), Fails("y"));

        output.Summary.Should().NotContain("second failure");
    }

    [Fact]
    public async Task A_third_call_identical_to_a_failed_one_is_not_run_and_counts_as_a_failure()
    {
        var failures = new RepeatedFailures();
        var runs = 0;
        await failures.RunAsync(Call("draft_game", """{"a":1}"""), Fails("x", () => runs++));
        await failures.RunAsync(Call("draft_game", """{"a":2}"""), Fails("x", () => runs++));

        var output = await failures.RunAsync(Call("draft_game", """{"a":1}"""), Fails("x", () => runs++));

        runs.Should().Be(2);
        output.IsError.Should().BeTrue();
        output.Summary.Should().Be($"{ToolHeadline.Failed}\n{RepeatedFailures.NotRun("draft_game")}");
    }

    [Fact]
    public async Task A_second_identical_call_is_still_run_and_a_third_with_new_arguments_is_run()
    {
        var failures = new RepeatedFailures();
        var runs = 0;
        await failures.RunAsync(Call("draft_game", """{"a":1}"""), Fails("x", () => runs++));
        await failures.RunAsync(Call("draft_game", """{"a":1}"""), Fails("x", () => runs++));
        await failures.RunAsync(Call("draft_game", """{"a":3}"""), Fails("x", () => runs++));

        runs.Should().Be(3);
    }

    [Fact]
    public async Task A_call_the_person_said_no_to_is_no_failure_of_the_tool()
    {
        var failures = new RepeatedFailures();
        var rejected = new ToolPermission("r", "p", [], "t", null, null, ToolPermission.Rejected);
        for (var i = 0; i < 3; i++)
        {
            var output = await failures.RunAsync(
                Call("install_server"), () => Task.FromResult(new ToolOutput("Failed", IsError: true, Permission: rejected)));
            output.Summary.Should().Be("Failed");
        }
    }

    [Fact]
    public async Task A_failure_the_caller_reports_uncounted_is_no_failure_of_the_tool()
    {
        var failures = new RepeatedFailures();
        for (var i = 0; i < 3; i++)
        {
            var output = await failures.RunAsync(Call("install_server"), Fails("use the skill first"), () => true);
            output.Summary.Should().Be("Error: use the skill first");
        }
    }

    [Fact]
    public async Task A_success_is_untouched_and_a_call_the_person_refused_is_no_failure()
    {
        var failures = new RepeatedFailures();
        var ok = await failures.RunAsync(Call("t"), () => Task.FromResult(new ToolOutput("fine")));
        ok.Summary.Should().Be("fine");

        for (var i = 0; i < 3; i++)
        {
            var refused = await failures.RunAsync(
                Call("t"), () => Task.FromResult(new ToolOutput("Error: no", IsError: true, Closes: true)));
            refused.Summary.Should().Be("Error: no");
        }
    }
}
