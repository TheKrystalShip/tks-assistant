using System.Runtime.CompilerServices;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A host may have something other than the language model answer a turn, and nothing above it changes.</summary>
public sealed class TurnRunnerTests
{
    /// <summary>Calls one tool of the turn through the turn itself, and answers with what came of it.</summary>
    private sealed class Elsewhere : ITurnRunner
    {
        public bool Ready => true;

        public async IAsyncEnumerable<AgentEvent> RunStreamAsync(AgentTurn turn, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var tool = turn.Tools.Single(t => t.Name == "get_status");
            var arguments = System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["name"] = "factorio" });
            yield return AgentEvent.ToolStart(tool.Tool, arguments, "x_1");
            var output = await turn.Dispatcher!.ExecuteAsync(new LlmToolCall(tool.Tool, arguments, "x_1"), cancellationToken);
            yield return AgentEvent.ToolResult(tool.Tool, output.Summary, "x_1");
            yield return AgentEvent.Token("It is ");
            yield return AgentEvent.Token(output.Summary + ".");
            yield return AgentEvent.Final($"It is {output.Summary}.");
        }
    }

    [Fact]
    public async Task A_turn_is_answered_by_the_runner_the_host_registered_with_the_agents_own_tools_and_the_language_model_is_asked_nothing()
    {
        await using var fx = new HarnessFixture(configure: builder => builder.Services.AddSingleton<ITurnRunner, Elsewhere>());
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "is factorio up?");
        var told = await stream.EndedAsync(_ => new ToolResultPost { Text = "running" });

        told.Reply.Should().Be("It is running.");
        fx.Scheduler.Requests.Should().BeEmpty();
    }
}
